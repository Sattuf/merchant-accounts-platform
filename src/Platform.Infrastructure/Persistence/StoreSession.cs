using Platform.Application;
using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Infrastructure.Persistence;

/// <summary>
/// Implements the Application's unit of work over a row session. Builds aggregates from rows, writes rows in an order the
/// database's immediate foreign keys accept, and appends each aggregate's pending events in the same transaction (outbox).
/// </summary>
internal sealed class StoreSession(IRowSession rows, UserId? actor) : IStoreSession
{
    private readonly Guid? _actor = actor?.Value;

    public Task CommitAsync(CancellationToken ct = default) => rows.CommitAsync(ct);

    public ValueTask DisposeAsync() => rows.DisposeAsync();

    private async Task EventsAsync(IEnumerable<IDomainEvent> events, Guid? contextMerchant, CancellationToken ct)
    {
        foreach (var e in events) await rows.InsertEventAsync(EventEnvelope.ToRow(e, contextMerchant, _actor), ct);
    }

    private async Task EventsAsync<TId>(AggregateRoot<TId> aggregate, Guid? contextMerchant, CancellationToken ct) where TId : struct
    {
        await EventsAsync(aggregate.DomainEvents, contextMerchant, ct);
        aggregate.ClearDomainEvents();
    }

    // ───── Identity ─────
    public async Task<AppUser?> FindUserByEmailAsync(string email, CancellationToken ct = default) =>
        await rows.FindUserByEmailAsync(email, ct) is { } r ? RowMapper.FromRow(r) : null;

    public async Task<AppUser?> GetUserAsync(UserId id, CancellationToken ct = default) =>
        await rows.GetUserAsync(id.Value, ct) is { } r ? RowMapper.FromRow(r) : null;

    public Task<int> CountUsersAsync(CancellationToken ct = default) => rows.CountUsersAsync(ct);

    public Task AddUserAsync(AppUser user, CancellationToken ct = default) => rows.InsertUserAsync(RowMapper.ToRow(user), ct);

    public Task UpdateUserAsync(AppUser user, CancellationToken ct = default) => rows.UpdateUserAsync(RowMapper.ToRow(user), ct);

    // ───── Tenancy ─────
    public async Task<Merchant?> GetMerchantAsync(MerchantId id, CancellationToken ct = default) =>
        await rows.GetMerchantAsync(id.Value, ct) is { } r ? RowMapper.FromRow(r) : null;

    public async Task<IReadOnlyList<Merchant>> ListMerchantsAsync(CancellationToken ct = default) =>
        (await rows.ListMerchantsAsync(ct)).Select(RowMapper.FromRow).ToList();

    public async Task AddMerchantAsync(Merchant merchant, CancellationToken ct = default)
    {
        await rows.InsertMerchantAsync(RowMapper.ToRow(merchant), ct);
        await EventsAsync(merchant, merchant.Id.Value, ct);
    }

    public async Task UpdateMerchantAsync(Merchant merchant, CancellationToken ct = default)
    {
        await rows.UpdateMerchantAsync(RowMapper.ToRow(merchant), ct);
        await EventsAsync(merchant, merchant.Id.Value, ct);
    }

    // ───── Parties ─────
    public async Task<Party?> GetPartyAsync(MerchantId merchantId, PartyId id, CancellationToken ct = default)
    {
        if (await rows.GetPartyAsync(merchantId.Value, id.Value, ct) is not { } r) return null;
        return RowMapper.FromRow(r, await rows.ListAliasesAsync(merchantId.Value, id.Value, ct));
    }

    public async Task<IReadOnlyList<Party>> ListPartiesAsync(MerchantId merchantId, CancellationToken ct = default)
    {
        var parties = await rows.ListPartiesAsync(merchantId.Value, ct);
        var aliases = (await rows.ListAliasesAsync(merchantId.Value, null, ct)).ToLookup(a => a.PartyId);
        return parties.Select(p => RowMapper.FromRow(p, aliases[p.Id])).ToList();
    }

    public Task LockPartyAsync(MerchantId merchantId, PartyId id, CancellationToken ct = default) => rows.LockPartyAsync(merchantId.Value, id.Value, ct);

    public async Task AddPartyAsync(Party party, CancellationToken ct = default)
    {
        await rows.InsertPartyAsync(RowMapper.ToRow(party), ct);
        await rows.InsertMissingAliasesAsync(RowMapper.AliasRows(party), ct);
        await EventsAsync(party, party.MerchantId.Value, ct);
    }

    public async Task UpdatePartyAsync(Party party, CancellationToken ct = default)
    {
        await rows.UpdatePartyAsync(RowMapper.ToRow(party), ct);
        await rows.InsertMissingAliasesAsync(RowMapper.AliasRows(party), ct);
        await EventsAsync(party, party.MerchantId.Value, ct);
    }

    public async Task<IReadOnlyList<PartyBalanceRow>> ListBalancesAsync(MerchantId merchantId, CancellationToken ct = default) =>
        (await rows.ListBalancesAsync(merchantId.Value, ct))
            .Select(b => new PartyBalanceRow(new PartyId(b.PartyId), Enum.Parse<CurrencyCode>(b.Currency), b.Balance)).ToList();

    // ───── Rates ─────
    public async Task<ExchangeRateQuote?> GetQuoteAsync(RateQuoteId id, CancellationToken ct = default) =>
        await rows.GetQuoteAsync(id.Value, ct) is { } r ? RowMapper.FromRow(r) : null;

    public async Task<IReadOnlyList<ExchangeRateQuote>> ListQuotesAsync(CurrencyPair? pair, bool activeOnly, int limit, CancellationToken ct = default) =>
        (await rows.ListQuotesAsync(pair?.Base.ToString(), pair?.Quote.ToString(), activeOnly, limit, ct)).Select(RowMapper.FromRow).ToList();

    public async Task AddQuoteAsync(ExchangeRateQuote quote, CancellationToken ct = default)
    {
        await rows.InsertQuoteAsync(RowMapper.ToRow(quote), ct);
        await EventsAsync(quote, null, ct);
    }

    public async Task UpdateQuoteAsync(ExchangeRateQuote quote, CancellationToken ct = default)
    {
        await rows.UpdateQuoteAsync(RowMapper.ToRow(quote), ct);
        await EventsAsync(quote, null, ct);
    }

    // ───── Ledger ─────
    private async Task<IReadOnlyList<AccountTransaction>> TransactionsAsync(IReadOnlyList<TransactionRow> list, CancellationToken ct)
    {
        if (list.Count == 0) return [];
        var docs = (await rows.ListTransactionDocumentsAsync(list.Select(t => t.Id).ToList(), ct)).ToLookup(d => d.TransactionId, d => d.DocumentId);
        return list.Select(t => RowMapper.FromRow(t, docs[t.Id])).ToList();
    }

    public async Task<AccountTransaction?> GetTransactionAsync(MerchantId merchantId, TransactionId id, CancellationToken ct = default) =>
        await rows.GetTransactionAsync(merchantId.Value, id.Value, ct) is { } r ? (await TransactionsAsync([r], ct))[0] : null;

    public async Task<AccountTransaction?> FindTransactionByKeyAsync(MerchantId merchantId, IdempotencyKey key, CancellationToken ct = default) =>
        await rows.FindTransactionByKeyAsync(merchantId.Value, key.Value, ct) is { } r ? (await TransactionsAsync([r], ct))[0] : null;

    public async Task<IReadOnlyList<AccountTransaction>> ListPartyTransactionsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default) =>
        await TransactionsAsync(await rows.ListTransactionsByPartyAsync(merchantId.Value, partyId.Value, ct), ct);

    private async Task InsertTransactionAsync(AccountTransaction tx, CancellationToken ct)
    {
        await rows.InsertTransactionAsync(RowMapper.ToRow(tx), ct);
        if (tx.SupportingDocuments.Count > 0)
            await rows.ReplaceTransactionDocumentsAsync(tx.MerchantId.Value, tx.Id.Value, tx.SupportingDocuments.Select(d => d.Value).ToList(), ct);
        await EventsAsync(tx, tx.MerchantId.Value, ct);
    }

    private async Task WriteTransactionAsync(AccountTransaction tx, CancellationToken ct)
    {
        await rows.UpdateTransactionAsync(RowMapper.ToRow(tx), ct);
        if (tx.IsDraft)
            await rows.ReplaceTransactionDocumentsAsync(tx.MerchantId.Value, tx.Id.Value, tx.SupportingDocuments.Select(d => d.Value).ToList(), ct);
        await EventsAsync(tx, tx.MerchantId.Value, ct);
    }

    public Task AddTransactionAsync(AccountTransaction transaction, CancellationToken ct = default) => InsertTransactionAsync(transaction, ct);

    public Task UpdateTransactionAsync(AccountTransaction transaction, CancellationToken ct = default) => WriteTransactionAsync(transaction, ct);

    public async Task DeleteTransactionAsync(AccountTransaction transaction, CancellationToken ct = default)
    {
        await rows.ReplaceTransactionDocumentsAsync(transaction.MerchantId.Value, transaction.Id.Value, [], ct);
        await rows.DeleteTransactionAsync(transaction.MerchantId.Value, transaction.Id.Value, ct);
    }

    public async Task<IReadOnlyList<TransactionId>> ListTransactionsOfDocumentAsync(MerchantId merchantId, DocumentId documentId, CancellationToken ct = default) =>
        (await rows.ListTransactionIdsOfDocumentAsync(merchantId.Value, documentId.Value, ct)).Select(id => new TransactionId(id)).ToList();

    private async Task<CurrencyConversion> ConversionAsync(ConversionRow r, CancellationToken ct) =>
        RowMapper.FromRow(r, await TransactionsAsync(await rows.ListTransactionsByConversionAsync(r.MerchantId, r.Id, ct), ct));

    public async Task<CurrencyConversion?> GetConversionAsync(MerchantId merchantId, ConversionId id, CancellationToken ct = default) =>
        await rows.GetConversionAsync(merchantId.Value, id.Value, ct) is { } r ? await ConversionAsync(r, ct) : null;

    public async Task<CurrencyConversion?> FindConversionByKeyAsync(MerchantId merchantId, IdempotencyKey key, CancellationToken ct = default) =>
        await rows.FindConversionByKeyAsync(merchantId.Value, key.Value, ct) is { } r ? await ConversionAsync(r, ct) : null;

    public async Task<IReadOnlyList<CurrencyConversion>> ListPartyConversionsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default)
    {
        var conversions = await rows.ListConversionsByPartyAsync(merchantId.Value, partyId.Value, ct);
        if (conversions.Count == 0) return [];
        var legs = (await ListPartyTransactionsAsync(merchantId, partyId, ct)).Where(t => t.ConversionId is not null).ToLookup(t => t.ConversionId!.Value.Value);
        return conversions.Select(c => RowMapper.FromRow(c, legs[c.Id].ToList())).ToList();
    }

    public async Task AddConversionAsync(CurrencyConversion conversion, CancellationToken ct = default)
    {
        await rows.InsertConversionAsync(RowMapper.ToRow(conversion), ct);
        foreach (var leg in conversion.Legs) await InsertTransactionAsync(leg, ct);
        await EventsAsync(conversion, conversion.MerchantId.Value, ct);
    }

    public async Task UpdateConversionAsync(CurrencyConversion conversion, CancellationToken ct = default)
    {
        await rows.UpdateConversionAsync(RowMapper.ToRow(conversion), ct);
        foreach (var leg in conversion.Legs) await WriteTransactionAsync(leg, ct);
        await EventsAsync(conversion, conversion.MerchantId.Value, ct);
    }

    // ───── Documents ─────
    private async Task<Document> DocumentAsync(DocumentRow r, CancellationToken ct)
    {
        var pages = await rows.ListPagesAsync(r.Id, ct);
        var assets = pages.Count == 0 ? [] : await rows.ListAssetsAsync(pages.Select(p => p.Id).ToList(), ct);
        return RowMapper.FromRow(r, pages, assets);
    }

    public async Task<Document?> GetDocumentAsync(DocumentId id, CancellationToken ct = default) =>
        await rows.GetDocumentAsync(id.Value, ct) is { } r ? await DocumentAsync(r, ct) : null;

    public async Task<IReadOnlyList<Document>> ListDocumentsAsync(DocumentStatus? status, MerchantId? merchantId, int limit, CancellationToken ct = default)
    {
        var list = await rows.ListDocumentsAsync(status?.ToString(), merchantId?.Value, limit, ct);
        var result = new List<Document>(list.Count);
        foreach (var r in list) result.Add(await DocumentAsync(r, ct));
        return result;
    }

    public async Task<IReadOnlyList<DocumentId>> FindDocumentsByHashAsync(Sha256Hash hash, CancellationToken ct = default) =>
        (await rows.FindDocumentsByHashAsync(hash.Value, ct)).Select(id => new DocumentId(id)).ToList();

    /// <summary>Pages need a merchant (composite key); an unassigned document's pages are written when it is assigned.</summary>
    private async Task PagesAsync(Document document, CancellationToken ct)
    {
        if (document.MerchantId is not { } m || document.Pages.Count == 0) return;
        await rows.InsertMissingPagesAsync(RowMapper.PageRows(document, m.Value), RowMapper.AssetRows(document, m.Value), ct);
    }

    public async Task AddDocumentAsync(Document document, CancellationToken ct = default)
    {
        await rows.InsertDocumentAsync(RowMapper.ToRow(document), ct);
        await PagesAsync(document, ct);
        await EventsAsync(document, document.MerchantId?.Value, ct);
    }

    public async Task UpdateDocumentAsync(Document document, CancellationToken ct = default)
    {
        await rows.UpdateDocumentAsync(RowMapper.ToRow(document), ct);
        await PagesAsync(document, ct);
        await EventsAsync(document, document.MerchantId?.Value, ct);
    }

    public Task AddProcessingRunAsync(ProcessingRun run, MerchantId merchantId, CancellationToken ct = default) =>
        rows.InsertProcessingRunAsync(RowMapper.ToRow(run, merchantId.Value), ct);

    public async Task<IReadOnlyList<ProcessingRun>> ListProcessingRunsAsync(DocumentId documentId, CancellationToken ct = default) =>
        (await rows.ListProcessingRunsAsync(documentId.Value, ct)).Select(RowMapper.FromRow).ToList();

    public async Task<ExtractionRecord?> GetCurrentExtractionAsync(DocumentId documentId, CancellationToken ct = default)
    {
        if (await rows.GetCurrentExtractionAsync(documentId.Value, ct) is not { } r) return null;
        var entries = await rows.ListEntriesAsync(r.Id, ct);
        var fields = entries.Count == 0 ? [] : await rows.ListFieldsAsync(entries.Select(e => e.Id).ToList(), ct);
        return RowMapper.FromRow(r, entries, fields, await rows.ListObservationsAsync(r.Id, ct));
    }

    public async Task AddExtractionAsync(ExtractionRecord record, ExtractionRecord? previous, CancellationToken ct = default)
    {
        if (previous is not null) await rows.UpdateExtractionAsync(RowMapper.ToRow(previous), ct);   // one current version per document
        await rows.InsertExtractionAsync(RowMapper.ToRow(record), ct);
        foreach (var observation in record.Observations) await rows.InsertObservationAsync(RowMapper.ToRow(observation, record), ct);
        await WriteEntriesAsync(record, ct);
        await EventsAsync(record, record.MerchantId.Value, ct);
    }

    public async Task UpdateExtractionAsync(ExtractionRecord record, CancellationToken ct = default)
    {
        await rows.UpdateExtractionAsync(RowMapper.ToRow(record), ct);
        await WriteEntriesAsync(record, ct);
        await EventsAsync(record, record.MerchantId.Value, ct);
    }

    private async Task WriteEntriesAsync(ExtractionRecord record, CancellationToken ct)
    {
        foreach (var entry in record.Entries)
        {
            await rows.UpsertEntryAsync(RowMapper.ToRow(entry, record), ct);
            foreach (var field in RowMapper.FieldRows(entry, record)) await rows.UpsertFieldAsync(field, ct);
        }
    }

    // ───── Statements ─────
    public async Task<GeneratedStatement?> GetStatementAsync(MerchantId merchantId, StatementId id, CancellationToken ct = default) =>
        await rows.GetStatementAsync(merchantId.Value, id.Value, ct) is { } r ? RowMapper.FromRow(r) : null;

    public async Task<IReadOnlyList<GeneratedStatement>> ListStatementsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default) =>
        (await rows.ListStatementsAsync(merchantId.Value, partyId.Value, ct)).Select(RowMapper.FromRow).ToList();

    public async Task AddStatementAsync(GeneratedStatement statement, CancellationToken ct = default)
    {
        await rows.InsertStatementAsync(RowMapper.ToRow(statement), ct);
        await EventsAsync(statement, statement.MerchantId.Value, ct);
    }

    public async Task UpdateStatementAsync(GeneratedStatement statement, CancellationToken ct = default)
    {
        await rows.UpdateStatementAsync(RowMapper.ToRow(statement), ct);
        await EventsAsync(statement, statement.MerchantId.Value, ct);
    }

    // ───── Audit ─────
    public async Task<IReadOnlyList<AuditEntry>> ListEventsAsync(MerchantId? merchantId, Guid? aggregateId, int limit, CancellationToken ct = default) =>
        (await rows.ListEventsAsync(merchantId?.Value, aggregateId, limit, ct))
            .Select(e => new AuditEntry(e.Id, e.MerchantId is { } m ? new MerchantId(m) : null, e.EventType, e.AggregateId, e.Payload, e.OccurredAt,
                e.Actor is { } a ? new UserId(a) : null))
            .ToList();
}
