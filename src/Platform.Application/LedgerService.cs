using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

public sealed record LineInput(string Description, string? Quantity, string? Unit, string? UnitPrice, string? Total);

public sealed record CreateTransactionRequest(Guid PartyId, string Type, string? Direction, string Amount, string Currency, string Date,
    string? Description, IReadOnlyList<LineInput>? Lines, IReadOnlyList<Guid>? DocumentIds, bool PostNow);

public sealed record UpdateTransactionRequest(string? Direction, string Amount, string Currency, string Date, string? Description,
    IReadOnlyList<LineInput>? Lines);

public sealed record ReverseRequest(string Reason);

public sealed record ReverseResult(TransactionView Original, IReadOnlyList<TransactionView> Reversals);

public sealed class LedgerService(IPlatformStore store, IClock clock, PlatformOptions options)
{
    private CurrencyRegistry Registry => options.Currencies;

    public async Task<PartyDetailView> GetPartyAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        var transactions = await s.ListPartyTransactionsAsync(merchantId, partyId, ct);
        var conversions = await s.ListPartyConversionsAsync(merchantId, partyId, ct);
        var balances = Balances(partyId, transactions, AllTime);
        return new PartyDetailView(
            party.ToSummary(merchant.Settings, balances, Registry),
            NewestFirst(transactions).Select(t => t.ToView(Registry)).ToList(),
            conversions.OrderByDescending(c => c.Date).ThenByDescending(c => c.Id.Value).Select(c => c.ToView(Registry)).ToList());
    }

    public async Task<PartyBalancesView> BalancesAsync(MerchantId merchantId, PartyId partyId, string? from, string? to, CancellationToken ct = default)
    {
        var fromDate = Input.OptionalDate(from, "from");
        var toDate = Input.OptionalDate(to, "to") ?? clock.Today;
        await using var s = await store.BeginAsync(null, ct);
        _ = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        var transactions = await s.ListPartyTransactionsAsync(merchantId, partyId, ct);
        return BalanceCalculator.Calculate(partyId, transactions, fromDate, toDate).ToView(Registry);
    }

    public async Task<TransactionView> CreateAsync(MerchantId merchantId, CreateTransactionRequest request, string? idempotencyKey, UserId by,
        CancellationToken ct = default)
    {
        Guard.Actor(by);
        var key = Input.Key(idempotencyKey);
        var partyId = new PartyId(request.PartyId);
        await using var s = await store.BeginAsync(by, ct);
        var party = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        await s.LockPartyAsync(merchantId, partyId, ct);

        var newTx = new NewTransaction(party, Input.Enum<TransactionType>(request.Type, "type"),
            Input.OptionalEnum<EntryDirection>(request.Direction, "direction"), Input.Money(request.Amount, request.Currency),
            Input.Date(request.Date, "date"), key, request.Description, Lines(request.Lines));

        var replay = IdempotencyGuard.Replay(await s.FindTransactionByKeyAsync(merchantId, key, ct), e => e.MatchesRequest(newTx));
        if (replay is not null) return replay.ToView(Registry);

        var tx = AccountTransaction.CreateDraft(merchantId, newTx, by, clock.Now, Registry);
        foreach (var documentId in request.DocumentIds ?? [])
        {
            var document = await s.GetDocumentAsync(new DocumentId(documentId), ct) ?? throw new NotFoundException("Document");
            tx.AttachSupportingDocument(document.Id, document.MerchantId);
        }
        if (request.PostNow)
        {
            tx.Post(by, clock.Now, clock.Today, await s.ListPartyTransactionsAsync(merchantId, partyId, ct));
        }
        await s.AddTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
        return tx.ToView(Registry);
    }

    public async Task<TransactionView> UpdateAsync(MerchantId merchantId, TransactionId id, UpdateTransactionRequest request, UserId by,
        CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var tx = await LoadLockedAsync(s, merchantId, id, ct);
        tx.UpdateDraft(Input.Money(request.Amount, request.Currency), Input.OptionalEnum<EntryDirection>(request.Direction, "direction"),
            Input.Date(request.Date, "date"), request.Description, Lines(request.Lines), Registry);
        await s.UpdateTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
        return tx.ToView(Registry);
    }

    public async Task DeleteAsync(MerchantId merchantId, TransactionId id, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var tx = await LoadLockedAsync(s, merchantId, id, ct);
        tx.EnsureDeletable();
        await s.DeleteTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
    }

    public async Task<TransactionView> AttachDocumentAsync(MerchantId merchantId, TransactionId id, DocumentId documentId, UserId by,
        CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var tx = await LoadLockedAsync(s, merchantId, id, ct);
        var document = await s.GetDocumentAsync(documentId, ct) ?? throw new NotFoundException("Document");
        tx.AttachSupportingDocument(document.Id, document.MerchantId);
        await s.UpdateTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
        return tx.ToView(Registry);
    }

    public async Task<TransactionView> PostAsync(MerchantId merchantId, TransactionId id, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var tx = await LoadLockedAsync(s, merchantId, id, ct);
        tx.Post(by, clock.Now, clock.Today, await s.ListPartyTransactionsAsync(merchantId, tx.PartyId, ct));
        await s.UpdateTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
        return tx.ToView(Registry);
    }

    public async Task<ReverseResult> ReverseAsync(MerchantId merchantId, TransactionId id, ReverseRequest request, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var tx = await LoadLockedAsync(s, merchantId, id, ct);
        var reversal = tx.Reverse(request.Reason, by, clock.Now, clock.Today, await s.ListPartyConversionsAsync(merchantId, tx.PartyId, ct));
        await s.AddTransactionAsync(reversal, ct);
        await s.UpdateTransactionAsync(tx, ct);
        await s.CommitAsync(ct);
        return new ReverseResult(tx.ToView(Registry), [reversal.ToView(Registry)]);
    }

    /// <summary>Loads the transaction, locks its party, then reloads so the state read is the state locked.</summary>
    private static async Task<AccountTransaction> LoadLockedAsync(IStoreSession s, MerchantId merchantId, TransactionId id, CancellationToken ct)
    {
        var first = await s.GetTransactionAsync(merchantId, id, ct) ?? throw new NotFoundException("Transaction");
        await s.LockPartyAsync(merchantId, first.PartyId, ct);
        return await s.GetTransactionAsync(merchantId, id, ct) ?? throw new NotFoundException("Transaction");
    }

    internal static readonly BusinessDate AllTime = new(DateOnly.MaxValue);

    /// <summary>Same order as balances (date, posting time, id), newest first.</summary>
    internal static IEnumerable<AccountTransaction> NewestFirst(IEnumerable<AccountTransaction> transactions) =>
        transactions.OrderByDescending(t => t.TransactionDate).ThenByDescending(t => t.PostedAt ?? t.RecordedAt).ThenByDescending(t => t.Id);

    internal static IReadOnlyList<TransactionLine>? Lines(IReadOnlyList<LineInput>? lines) =>
        lines?.Where(l => !string.IsNullOrWhiteSpace(l.Description))
            .Select(l => new TransactionLine(l.Description, Input.OptionalDecimal(l.Quantity, "quantity"), l.Unit,
                Input.OptionalDecimal(l.UnitPrice, "unitPrice"), Input.OptionalDecimal(l.Total, "total")))
            .ToList();

    internal static IReadOnlyList<PartyBalanceRow> Balances(PartyId partyId, IReadOnlyList<AccountTransaction> transactions, BusinessDate asOf) =>
        transactions.Where(t => t.AffectsBalance).Select(t => t.Amount.Currency).Distinct()
            .Select(c => new PartyBalanceRow(partyId, c, BalanceCalculator.BalanceOf(partyId, c, transactions, asOf).Value))
            .ToList();
}
