using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Application;

public sealed record GenerateStatementRequest(string From, string To, string? DisplayMode, string? ConsolidationCurrency);

public sealed record StatementFile(byte[] Content, string FileName);

public sealed class StatementsService(IPlatformStore store, IFileStorage files, IStatementExcelWriter excel, IClock clock, PlatformOptions options)
{
    private CurrencyRegistry Registry => options.Currencies;

    public async Task<IReadOnlyList<StatementSummaryView>> ListAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        _ = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        return (await s.ListStatementsAsync(merchantId, partyId, ct)).OrderByDescending(x => x.GeneratedAt).Select(x => x.ToSummary()).ToList();
    }

    /// <summary>
    /// Freezes a snapshot of the party's account for the period. A consolidated statement adds a display-only equivalent (D7)
    /// at the latest market mid rate of each currency against the display currency.
    /// </summary>
    public async Task<StatementView> GenerateAsync(MerchantId merchantId, PartyId partyId, GenerateStatementRequest request, UserId by,
        CancellationToken ct = default)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        var mode = Input.OptionalEnum<StatementDisplayMode>(request.DisplayMode, "displayMode") ?? party.EffectiveStatementDisplayMode(merchant.Settings);
        ConsolidationRequest? consolidation = null;
        if (mode == StatementDisplayMode.Consolidated)
        {
            var display = Input.OptionalEnum<CurrencyCode>(request.ConsolidationCurrency, "consolidationCurrency") ?? CurrencyCode.USD;
            var rates = new Dictionary<CurrencyCode, RateSnapshot>();
            foreach (var currency in new[] { CurrencyCode.USD, CurrencyCode.TRY, CurrencyCode.SYP }.Where(c => c != display))
            {
                if (await RateBook.LatestAsync(s, MarketPairs.For(currency, display), ct) is { } quote)
                {
                    rates[currency] = RateResolver.Resolve(quote, RatePolicy.Mid, merchant.Settings.ByDirection, SettlementDirection.ReceivingFromParty)!;
                }
            }
            consolidation = new ConsolidationRequest(display, rates);
        }
        var transactions = await s.ListPartyTransactionsAsync(merchantId, partyId, ct);
        var statement = GeneratedStatement.Generate(merchantId, party, Input.Date(request.From, "from"), Input.Date(request.To, "to"), mode,
            transactions, consolidation, Registry, by, clock.Now);
        await s.AddStatementAsync(statement, ct);
        await s.CommitAsync(ct);
        return statement.ToView(merchant.Name, party.DisplayName, isStale: false, Registry);
    }

    public async Task<StatementView> GetAsync(MerchantId merchantId, StatementId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        return await ViewAsync(s, merchantId, await s.GetStatementAsync(merchantId, id, ct) ?? throw new NotFoundException("Statement"), ct);
    }

    /// <summary>Writes the Excel file (once) and marks the statement exported. Returns the file.</summary>
    public async Task<StatementFile> ExportExcelAsync(MerchantId merchantId, StatementId id, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var statement = await s.GetStatementAsync(merchantId, id, ct) ?? throw new NotFoundException("Statement");
        var view = await ViewAsync(s, merchantId, statement, ct);
        var name = $"statement-{view.PartyName}-{view.Summary.PeriodFrom}-{view.Summary.PeriodTo}.xlsx";
        // The file is written once; later exports (also of delivered statements, whose status no longer records it) reuse it.
        var key = statement.ExcelStorageKey ?? $"statements/{merchantId}/{id}.xlsx";
        if (await files.OpenAsync(key, ct) is { } stream)
        {
            await using (stream)
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, ct);
                return new StatementFile(copy.ToArray(), name);
            }
        }
        var bytes = excel.Write(view);
        await files.SaveAsync(key, new MemoryStream(bytes), ct);
        if (statement.Status is StatementStatus.Generated or StatementStatus.Exported)
        {
            statement.MarkExported(null, key);
            await s.UpdateStatementAsync(statement, ct);
            await s.CommitAsync(ct);
        }
        return new StatementFile(bytes, name);
    }

    public async Task<StatementView> MarkDeliveredAsync(MerchantId merchantId, StatementId id, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var statement = await s.GetStatementAsync(merchantId, id, ct) ?? throw new NotFoundException("Statement");
        statement.MarkDelivered(clock.Now);
        await s.UpdateStatementAsync(statement, ct);
        await s.CommitAsync(ct);
        return await ViewAsync(s, merchantId, statement, ct);
    }

    public async Task<StatementView> SupersedeAsync(MerchantId merchantId, StatementId id, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var statement = await s.GetStatementAsync(merchantId, id, ct) ?? throw new NotFoundException("Statement");
        statement.MarkSuperseded();
        await s.UpdateStatementAsync(statement, ct);
        await s.CommitAsync(ct);
        return await ViewAsync(s, merchantId, statement, ct);
    }

    private async Task<StatementView> ViewAsync(IStoreSession s, MerchantId merchantId, GeneratedStatement statement, CancellationToken ct)
    {
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, statement.PartyId, ct) ?? throw new NotFoundException("Party");
        var stale = statement.IsStale(await s.ListPartyTransactionsAsync(merchantId, statement.PartyId, ct));
        return statement.ToView(merchant.Name, party.DisplayName, stale, Registry);
    }
}

public sealed class AuditService(IPlatformStore store)
{
    public async Task<IReadOnlyList<AuditView>> ListAsync(Guid? merchantId, Guid? aggregateId, int limit, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        return (await s.ListEventsAsync(merchantId is { } m ? new MerchantId(m) : null, aggregateId, Math.Clamp(limit, 1, 1000), ct))
            .Select(e => e.ToView()).ToList();
    }
}
