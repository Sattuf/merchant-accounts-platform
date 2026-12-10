using Platform.Domain.Currency;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Application;

/// <param name="TargetLegDirection">Debit or Credit; defaults to the related payment's direction.</param>
/// <param name="ManualRate">A rate typed by the accountant, in the market pair's orientation (e.g. USD/TRY = 34.10).</param>
public sealed record ConversionRequest(Guid PartyId, string? SourceAmount, string? SourceCurrency, string TargetCurrency, string? Kind,
    string? TargetLegDirection, Guid? RelatedPaymentId, string? ManualRate, string? Date);

public sealed record ConversionResult(ConversionView Conversion, IReadOnlyList<TransactionView> Legs);

public sealed class ConversionsService(IPlatformStore store, IClock clock, PlatformOptions options)
{
    private CurrencyRegistry Registry => options.Currencies;

    public async Task<ConversionPreviewView> PreviewAsync(MerchantId merchantId, ConversionRequest request, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var plan = await PlanAsync(s, merchantId, request, ct);
        if (plan.Kind == ConversionKind.Market && plan.Rate is null)
        {
            return new ConversionPreviewView(plan.Kind.ToString(), Formats.Amount(plan.Source.Amount, plan.Source.Currency, Registry),
                plan.Source.Currency.ToString(), "", plan.Target.ToString(), null, plan.Policy.ToString(), plan.Settlement.ToString(),
                RateRequired: true, null);
        }
        // Build (without saving) to run every domain rule and get the exact rounded amount and description.
        var conversion = CurrencyConversion.Create(merchantId, plan.ToNew(new IdempotencyKey("preview")), Registry, UserId.New(), clock.Now);
        return new ConversionPreviewView(plan.Kind.ToString(), Formats.Amount(conversion.Source.Amount, conversion.Source.Currency, Registry),
            conversion.Source.Currency.ToString(), Formats.Amount(conversion.Target.Amount, conversion.Target.Currency, Registry),
            conversion.Target.Currency.ToString(), conversion.Rate?.ToView(), plan.Policy.ToString(), plan.Settlement.ToString(), false,
            conversion.Description);
    }

    /// <summary>Creates and posts the conversion with both legs in one transaction (L05). Replays on the same Idempotency-Key (L08).</summary>
    public async Task<ConversionResult> CreateAsync(MerchantId merchantId, ConversionRequest request, string? idempotencyKey, UserId by,
        CancellationToken ct = default)
    {
        Guard.Actor(by);
        var key = Input.Key(idempotencyKey);
        await using var s = await store.BeginAsync(by, ct);
        await s.LockPartyAsync(merchantId, new PartyId(request.PartyId), ct);
        var plan = await PlanAsync(s, merchantId, request, ct);

        var existing = await s.FindConversionByKeyAsync(merchantId, key, ct);
        var replay = IdempotencyGuard.Replay(existing, c => c.PartyId == plan.Party.Id && c.Source == plan.Source
                                                          && c.Target.Currency == plan.Target && c.RelatedPaymentId == plan.Payment?.Id);
        if (replay is not null) return Result(replay);

        var conversion = CurrencyConversion.Create(merchantId, plan.ToNew(key), Registry, by, clock.Now);
        conversion.Post(by, clock.Now, clock.Today, plan.History, await s.ListPartyConversionsAsync(merchantId, plan.Party.Id, ct));
        await s.AddConversionAsync(conversion, ct);
        await s.CommitAsync(ct);
        return Result(conversion);
    }

    public async Task<ConversionResult> ReverseAsync(MerchantId merchantId, ConversionId id, ReverseRequest request, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var first = await s.GetConversionAsync(merchantId, id, ct) ?? throw new NotFoundException("Conversion");
        await s.LockPartyAsync(merchantId, first.PartyId, ct);
        var conversion = await s.GetConversionAsync(merchantId, id, ct) ?? throw new NotFoundException("Conversion");
        var reversals = conversion.Reverse(request.Reason, by, clock.Now, clock.Today);
        foreach (var reversal in reversals) await s.AddTransactionAsync(reversal, ct);
        await s.UpdateConversionAsync(conversion, ct);
        await s.CommitAsync(ct);
        return new ConversionResult(conversion.ToView(Registry), [.. conversion.Legs.Concat(reversals).Select(t => t.ToView(Registry))]);
    }

    private ConversionResult Result(CurrencyConversion c) => new(c.ToView(Registry), c.Legs.Select(l => l.ToView(Registry)).ToList());

    private sealed record Plan(Party Party, Money Source, CurrencyCode Target, ConversionKind Kind, EntryDirection TargetDirection,
        BusinessDate Date, RateSnapshot? Rate, RatePolicy Policy, SettlementDirection Settlement, AccountTransaction? Payment,
        IReadOnlyList<AccountTransaction> History)
    {
        public NewConversion ToNew(IdempotencyKey key) => new(Party, Source, Target, Kind, TargetDirection, Date, key, Rate, Payment);
    }

    private async Task<Plan> PlanAsync(IStoreSession s, MerchantId merchantId, ConversionRequest request, CancellationToken ct)
    {
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, new PartyId(request.PartyId), ct) ?? throw new NotFoundException("Party");
        var history = await s.ListPartyTransactionsAsync(merchantId, party.Id, ct);

        AccountTransaction? payment = null;
        if (request.RelatedPaymentId is { } paymentId)
        {
            payment = history.FirstOrDefault(t => t.Id.Value == paymentId) ?? throw new NotFoundException("Payment");
        }

        var sourceCurrency = Input.OptionalEnum<CurrencyCode>(request.SourceCurrency, "sourceCurrency") ?? payment?.Amount.Currency
                             ?? throw new DomainException(new("INPUT.Required", "'sourceCurrency' is required."));
        var sourceAmount = Input.OptionalDecimal(request.SourceAmount, "sourceAmount")
                           ?? (payment is not null && payment.Amount.Currency == sourceCurrency ? payment.Amount.Amount
                               : throw new DomainException(new("INPUT.Required", "'sourceAmount' is required.")));
        var source = new Money(sourceAmount, sourceCurrency);
        var target = Input.Enum<CurrencyCode>(request.TargetCurrency, "targetCurrency");
        var direction = Input.OptionalEnum<EntryDirection>(request.TargetLegDirection, "targetLegDirection") ?? payment?.Direction
                        ?? throw new DomainException(new("INPUT.Required", "'targetLegDirection' is required (Debit or Credit)."));
        var kind = Input.OptionalEnum<ConversionKind>(request.Kind, "kind")
                   ?? (new[] { sourceCurrency, target }.All(c => c is CurrencyCode.SYP or CurrencyCode.SYP_OLD) ? ConversionKind.Redenomination : ConversionKind.Market);
        var date = Input.OptionalDate(request.Date, "date") ?? clock.Today;
        var policy = party.EffectiveRatePolicy(merchant.Settings);
        // The target leg in Credit lowers what the party owes in the target currency: value is received from the party.
        var settlement = direction == EntryDirection.Credit ? SettlementDirection.ReceivingFromParty : SettlementDirection.PayingToParty;

        RateSnapshot? rate = null;
        if (kind == ConversionKind.Market && sourceCurrency != target
            && Registry.IsPostable(sourceCurrency) && Registry.IsPostable(target)
            && sourceCurrency != CurrencyCode.SYP_OLD && target != CurrencyCode.SYP_OLD)
        {
            var pair = MarketPairs.For(sourceCurrency, target);
            var market = await RateBook.LatestAsync(s, pair, ct);
            var manual = Input.OptionalDecimal(request.ManualRate, "manualRate");
            rate = manual is { } typed
                ? RateSnapshot.Override(pair, typed, policy, clock.Now, market)
                : market is null ? null : RateResolver.Resolve(market, policy, merchant.Settings.ByDirection, settlement);
        }
        return new Plan(party, source, target, kind, direction, date, rate, policy, settlement, payment, history);
    }
}
