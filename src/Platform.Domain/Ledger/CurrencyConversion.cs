using Platform.Domain.Currency;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Ledger;

public enum ConversionKind
{
    Market = 1,
    Redenomination = 2,
}

/// <summary>Pure conversion arithmetic. Rounding happens here and only here.</summary>
public static class ConversionCalculator
{
    public const decimal RedenominationRatio = 100m; // 100 SYP_OLD = 1 SYP

    /// <summary>L06: target = round(source × rate) when source is the pair base, round(source ÷ rate) when it is the quote.</summary>
    public static Money Convert(Money source, CurrencyCode target, RateSnapshot rate, CurrencyRegistry registry)
    {
        Guard.Against(!rate.Pair.Involves(source.Currency, target), "L06.PairMismatch",
            $"Rate {rate.Pair} does not convert {source.Currency} to {target}.");
        var raw = source.Currency == rate.Pair.Base
            ? source.Amount * rate.AppliedRate
            : source.Amount / rate.AppliedRate;
        return new Money(registry.Round(raw, target), target);
    }

    /// <summary>C05: SYP_OLD ↔ SYP at the fixed 100:1 ratio; no market quote and no rate policy.</summary>
    public static Money Redenominate(Money source, CurrencyCode target, CurrencyRegistry registry)
    {
        var raw = (source.Currency, target) switch
        {
            (CurrencyCode.SYP_OLD, CurrencyCode.SYP) => source.Amount / RedenominationRatio,
            (CurrencyCode.SYP, CurrencyCode.SYP_OLD) => source.Amount * RedenominationRatio,
            _ => throw new DomainException(new("C05.RedenominationPair", "Redenomination converts only between SYP_OLD and SYP.")),
        };
        return new Money(registry.Round(raw, target), target);
    }
}

public sealed record NewConversion(
    Party Party,
    Money Source,
    CurrencyCode TargetCurrency,
    ConversionKind Kind,
    EntryDirection TargetLegDirection,
    BusinessDate Date,
    IdempotencyKey IdempotencyKey,
    RateSnapshot? Rate = null,
    AccountTransaction? RelatedPayment = null);

/// <summary>
/// Explicit cross-currency settlement with two legs and a frozen rate (D4).
/// The source leg moves the amount out of the source currency; the target leg moves the converted amount into the target currency.
/// Both legs are posted together and reversed together (L05).
/// </summary>
public sealed class CurrencyConversion : AggregateRoot<ConversionId>
{
    public MerchantId MerchantId { get; private init; }
    public PartyId PartyId { get; private init; }
    public ConversionKind Kind { get; private init; }
    public Money Source { get; private init; }
    public Money Target { get; private init; }
    public RateSnapshot? Rate { get; private init; }
    public TransactionId? RelatedPaymentId { get; private init; }
    public BusinessDate Date { get; private init; }
    public string Description { get; private init; } = "";
    public TransactionStatus Status { get; private set; }
    public DateTimeOffset? PostedAt { get; private set; }
    public UserId? PostedBy { get; private set; }
    public DateTimeOffset? ReversedAt { get; private set; }
    public IdempotencyKey IdempotencyKey { get; private init; }

    /// <summary>Persisted as rows of account_transactions in the same database transaction as the conversion.</summary>
    public AccountTransaction SourceLeg { get; private init; } = null!;
    public AccountTransaction TargetLeg { get; private init; } = null!;

    private CurrencyConversion() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static CurrencyConversion Restore(ConversionId id, MerchantId merchantId, PartyId partyId, ConversionKind kind, Money source,
        Money target, RateSnapshot? rate, TransactionId? relatedPaymentId, BusinessDate date, string description, TransactionStatus status,
        DateTimeOffset? postedAt, UserId? postedBy, DateTimeOffset? reversedAt, IdempotencyKey key, IReadOnlyCollection<AccountTransaction> legs)
    {
        var sourceLeg = legs.SingleOrDefault(l => l.Type == TransactionType.ConversionLeg && l.Amount.Currency == source.Currency);
        var targetLeg = legs.SingleOrDefault(l => l.Type == TransactionType.ConversionLeg && l.Amount.Currency == target.Currency);
        Guard.Against(sourceLeg is null || targetLeg is null, "L05.LegsInconsistent", $"Conversion {id} is missing a leg.");
        return new CurrencyConversion
        {
            Id = id, MerchantId = merchantId, PartyId = partyId, Kind = kind, Source = source, Target = target, Rate = rate,
            RelatedPaymentId = relatedPaymentId, Date = date, Description = description, Status = status, PostedAt = postedAt,
            PostedBy = postedBy, ReversedAt = reversedAt, IdempotencyKey = key, SourceLeg = sourceLeg!, TargetLeg = targetLeg!,
        };
    }

    public static CurrencyConversion Create(MerchantId merchantId, NewConversion request, CurrencyRegistry registry, UserId by, DateTimeOffset now)
    {
        Guard.Actor(by);
        var source = request.Source;
        var targetCurrency = request.TargetCurrency;
        Guard.Against(request.Party.MerchantId != merchantId, "L01.PartyOfOtherMerchant", "The party belongs to another merchant.");
        Guard.Against(source.Amount <= 0, "C02.NonPositiveAmount", "Conversion amount must be greater than zero.");
        Guard.Against(!Guard.FitsScale(source.Amount, registry.Decimals(source.Currency)), "MONEY.TooPreciseForCurrency",
            $"{source.Currency} amounts have at most {registry.Decimals(source.Currency)} decimals.");
        Guard.Against(!registry.IsPostable(source.Currency) || !registry.IsPostable(targetCurrency), "C04.UnspecifiedSyp",
            "Choose SYP or SYP_OLD before converting.");
        Guard.Against(source.Currency == targetCurrency, "L05.SameCurrency", "A conversion needs two different currencies.");
        Guard.Against(!Enum.IsDefined(request.TargetLegDirection), "TX.UnknownDirection", "Unknown direction.");

        Money target;
        switch (request.Kind)
        {
            case ConversionKind.Market:
                Guard.Against(source.Currency == CurrencyCode.SYP_OLD || targetCurrency == CurrencyCode.SYP_OLD,
                    "CONV.MarketWithOldSyp", "Move SYP_OLD to SYP by redenomination before a market conversion.");
                Guard.Against(request.Rate is null, "CONV.RateRequired", "A market conversion requires a rate snapshot.");
                target = ConversionCalculator.Convert(source, targetCurrency, request.Rate!, registry);
                break;
            case ConversionKind.Redenomination:
                Guard.Against(request.Rate is not null, "C05.FixedRatio",
                    "Redenomination uses the fixed 100:1 ratio and accepts no other rate.");
                target = ConversionCalculator.Redenominate(source, targetCurrency, registry);
                break;
            default:
                throw new DomainException(new("CONV.UnknownKind", "Unknown conversion kind."));
        }
        Guard.Against(target.Amount <= 0, "CONV.TargetRoundsToZero", "The converted amount rounds to zero.");

        if (request.RelatedPayment is { } payment)
        {
            Guard.Against(payment.Type is not (TransactionType.PaymentReceived or TransactionType.PaymentMade),
                "CONV.RelatedNotPayment", "The related transaction must be a payment.");
            Guard.Against(payment.MerchantId != merchantId || payment.PartyId != request.Party.Id,
                "L01.PaymentOfOtherParty", "The payment belongs to another party or merchant.");
            Guard.Against(payment.Status != TransactionStatus.Posted, "CONV.PaymentNotPosted", "Post the payment before converting it.");
            Guard.Against(payment.Amount.Currency != source.Currency, "CONV.PaymentCurrency",
                "The conversion source currency must be the payment currency.");
            Guard.Against(source > payment.Amount, "CONV.ExceedsPayment", "The conversion cannot exceed the payment amount.");
            Guard.Against(request.TargetLegDirection != payment.Direction, "CONV.DirectionMismatchPayment",
                "Converting a payment moves it into the target currency in the payment's own direction.");
            Guard.Against(request.Date < payment.TransactionDate, "CONV.BeforePayment",
                "A settlement cannot be dated before its payment.");
        }

        var id = ConversionId.New();
        var description = Describe(source, target, request.Rate, request.RelatedPayment is not null, request.Date, registry);
        var conversion = new CurrencyConversion
        {
            Id = id,
            MerchantId = merchantId,
            PartyId = request.Party.Id,
            Kind = request.Kind,
            Source = source,
            Target = target,
            Rate = request.Rate,
            RelatedPaymentId = request.RelatedPayment?.Id,
            Date = request.Date,
            Description = description,
            Status = TransactionStatus.Draft,
            IdempotencyKey = request.IdempotencyKey,
            SourceLeg = AccountTransaction.CreateConversionLeg(merchantId, request.Party.Id, id, request.TargetLegDirection.Opposite(),
                source, request.Date, description, new IdempotencyKey($"conv:{id}:src"), by, now),
            TargetLeg = AccountTransaction.CreateConversionLeg(merchantId, request.Party.Id, id, request.TargetLegDirection,
                target, request.Date, description, new IdempotencyKey($"conv:{id}:tgt"), by, now),
        };
        return conversion;
    }

    public IReadOnlyList<AccountTransaction> Legs => [SourceLeg, TargetLeg];

    /// <summary>Posts both legs or neither (L05).</summary>
    /// <param name="partyHistory">Existing transactions of the party (must include the related payment, if any).</param>
    /// <param name="partyConversions">Existing conversions of the party: a payment is settled by at most one active conversion.</param>
    public void Post(UserId by, DateTimeOffset now, BusinessDate today, IReadOnlyCollection<AccountTransaction> partyHistory,
        IReadOnlyCollection<CurrencyConversion> partyConversions)
    {
        Guard.Actor(by);
        Guard.Against(Status != TransactionStatus.Draft, "L03.PostedIsImmutable", "Only a draft conversion can be posted.");
        // Defensive: legs must still carry exactly the converted amounts and opposite directions (L05, L06).
        Guard.Against(SourceLeg.Amount != Source || TargetLeg.Amount != Target || SourceLeg.Direction == TargetLeg.Direction,
            "L05.LegsInconsistent", "Conversion legs no longer match the conversion.");
        if (RelatedPaymentId is { } paymentId)
        {
            var payment = partyHistory.FirstOrDefault(t => t.Id == paymentId);
            Guard.Against(payment is null || payment.Status != TransactionStatus.Posted, "CONV.PaymentNotPosted",
                "The related payment is missing or no longer posted.");
            Guard.Against(partyConversions.Any(c => c.Id != Id && c.RelatedPaymentId == paymentId && c.Status == TransactionStatus.Posted),
                "CONV.PaymentAlreadySettled", "This payment is already settled by another conversion.");
        }
        SourceLeg.EnsureCanPost(today, partyHistory);
        TargetLeg.EnsureCanPost(today, partyHistory);
        SourceLeg.PostCore(by, now, today, partyHistory);
        TargetLeg.PostCore(by, now, today, partyHistory);
        Status = TransactionStatus.Posted;
        PostedAt = Guard.Utc(now);
        PostedBy = by;
        Raise(new CurrencyConversionPosted(Id, MerchantId, PartyId, Kind, Source, Target, Rate, RelatedPaymentId, PostedAt.Value));
    }

    /// <summary>Reverses both legs together (L05). Returns the two posted reversal transactions.</summary>
    public IReadOnlyList<AccountTransaction> Reverse(string reason, UserId by, DateTimeOffset now, BusinessDate today)
    {
        Guard.Against(Status == TransactionStatus.Reversed, "L04.AlreadyReversed", "This conversion was already reversed.");
        Guard.Against(Status != TransactionStatus.Posted, "L04.NotPosted", "Only a posted conversion can be reversed.");
        Guard.NotBlank(reason, "REV.ReasonRequired", "A reversal reason is required.");
        Guard.Actor(by);
        var reversals = new[]
        {
            SourceLeg.ReverseCore(reason, by, now, today),
            TargetLeg.ReverseCore(reason, by, now, today),
        };
        Status = TransactionStatus.Reversed;
        ReversedAt = Guard.Utc(now);
        return reversals;
    }

    private static string Describe(Money source, Money target, RateSnapshot? rate, bool isSettlement, BusinessDate date, CurrencyRegistry registry)
    {
        string Fmt(Money m) => $"{registry.Format(m.Amount, m.Currency)} {registry[m.Currency].Symbol}";
        var rateText = rate is null
            ? $"بنسبة ثابتة {ConversionCalculator.RedenominationRatio:0}:1"
            : $"بسعر {rate.AppliedRate.ToString("0.00######", System.Globalization.CultureInfo.InvariantCulture)} ({rate.Pair})";
        return isSettlement
            ? $"سُدِّد {Fmt(target)} بـ {Fmt(source)} {rateText} بتاريخ {date}"
            : $"تحويل {Fmt(source)} إلى {Fmt(target)} {rateText} بتاريخ {date}";
    }
}

public sealed record CurrencyConversionPosted(ConversionId ConversionId, MerchantId MerchantId, PartyId PartyId, ConversionKind Kind,
    Money Source, Money Target, RateSnapshot? Rate, TransactionId? RelatedPaymentId, DateTimeOffset OccurredAt) : IDomainEvent;
