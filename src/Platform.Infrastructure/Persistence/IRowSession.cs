namespace Platform.Infrastructure.Persistence;

/// <summary>
/// Row-level storage for one unit of work: the only part that differs between PostgreSQL and memory.
/// Aggregate assembly, events and ordering of writes live once in <see cref="StoreSession"/>.
/// </summary>
internal interface IRowSession : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct);

    Task<UserRow?> FindUserByEmailAsync(string email, CancellationToken ct);
    Task<UserRow?> GetUserAsync(Guid id, CancellationToken ct);
    Task<int> CountUsersAsync(CancellationToken ct);
    Task InsertUserAsync(UserRow row, CancellationToken ct);
    Task UpdateUserAsync(UserRow row, CancellationToken ct);

    Task<MerchantRow?> GetMerchantAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<MerchantRow>> ListMerchantsAsync(CancellationToken ct);
    Task InsertMerchantAsync(MerchantRow row, CancellationToken ct);
    Task UpdateMerchantAsync(MerchantRow row, CancellationToken ct);

    Task<PartyRow?> GetPartyAsync(Guid merchantId, Guid id, CancellationToken ct);
    Task<IReadOnlyList<PartyRow>> ListPartiesAsync(Guid merchantId, CancellationToken ct);
    Task<IReadOnlyList<PartyAliasRow>> ListAliasesAsync(Guid merchantId, Guid? partyId, CancellationToken ct);
    Task LockPartyAsync(Guid merchantId, Guid id, CancellationToken ct);
    Task InsertPartyAsync(PartyRow row, CancellationToken ct);
    Task UpdatePartyAsync(PartyRow row, CancellationToken ct);
    /// <summary>Aliases only grow: inserts the ones not stored yet (by normalized form).</summary>
    Task InsertMissingAliasesAsync(IEnumerable<PartyAliasRow> rows, CancellationToken ct);
    Task<IReadOnlyList<BalanceRow>> ListBalancesAsync(Guid merchantId, CancellationToken ct);

    Task<QuoteRow?> GetQuoteAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<QuoteRow>> ListQuotesAsync(string? baseCurrency, string? quoteCurrency, bool activeOnly, int limit, CancellationToken ct);
    Task InsertQuoteAsync(QuoteRow row, CancellationToken ct);
    Task UpdateQuoteAsync(QuoteRow row, CancellationToken ct);

    Task<TransactionRow?> GetTransactionAsync(Guid merchantId, Guid id, CancellationToken ct);
    Task<TransactionRow?> FindTransactionByKeyAsync(Guid merchantId, string key, CancellationToken ct);
    Task<IReadOnlyList<TransactionRow>> ListTransactionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct);
    Task<IReadOnlyList<TransactionRow>> ListTransactionsByConversionAsync(Guid merchantId, Guid conversionId, CancellationToken ct);
    Task<IReadOnlyList<TransactionDocumentRow>> ListTransactionDocumentsAsync(IReadOnlyCollection<Guid> transactionIds, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ListTransactionIdsOfDocumentAsync(Guid merchantId, Guid documentId, CancellationToken ct);
    Task InsertTransactionAsync(TransactionRow row, CancellationToken ct);
    Task UpdateTransactionAsync(TransactionRow row, CancellationToken ct);
    Task DeleteTransactionAsync(Guid merchantId, Guid id, CancellationToken ct);
    /// <summary>Makes the supporting documents of a draft exactly these.</summary>
    Task ReplaceTransactionDocumentsAsync(Guid merchantId, Guid transactionId, IReadOnlyCollection<Guid> documentIds, CancellationToken ct);

    Task<ConversionRow?> GetConversionAsync(Guid merchantId, Guid id, CancellationToken ct);
    Task<ConversionRow?> FindConversionByKeyAsync(Guid merchantId, string key, CancellationToken ct);
    Task<IReadOnlyList<ConversionRow>> ListConversionsByPartyAsync(Guid merchantId, Guid partyId, CancellationToken ct);
    Task InsertConversionAsync(ConversionRow row, CancellationToken ct);
    Task UpdateConversionAsync(ConversionRow row, CancellationToken ct);

    Task<DocumentRow?> GetDocumentAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<DocumentRow>> ListDocumentsAsync(string? status, Guid? merchantId, int limit, CancellationToken ct);
    Task<IReadOnlyList<Guid>> FindDocumentsByHashAsync(string sha256, CancellationToken ct);
    Task InsertDocumentAsync(DocumentRow row, CancellationToken ct);
    Task UpdateDocumentAsync(DocumentRow row, CancellationToken ct);
    Task<IReadOnlyList<DocumentPageRow>> ListPagesAsync(Guid documentId, CancellationToken ct);
    Task<IReadOnlyList<DocumentAssetRow>> ListAssetsAsync(IReadOnlyCollection<Guid> pageIds, CancellationToken ct);
    Task InsertMissingPagesAsync(IEnumerable<DocumentPageRow> pages, IEnumerable<DocumentAssetRow> assets, CancellationToken ct);

    Task InsertProcessingRunAsync(ProcessingRunRow row, CancellationToken ct);
    Task<IReadOnlyList<ProcessingRunRow>> ListProcessingRunsAsync(Guid documentId, CancellationToken ct);

    Task<ExtractionRecordRow?> GetCurrentExtractionAsync(Guid documentId, CancellationToken ct);
    Task InsertExtractionAsync(ExtractionRecordRow row, CancellationToken ct);
    Task UpdateExtractionAsync(ExtractionRecordRow row, CancellationToken ct);
    Task<IReadOnlyList<EntryRow>> ListEntriesAsync(Guid recordId, CancellationToken ct);
    Task<IReadOnlyList<FieldRow>> ListFieldsAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken ct);
    Task<IReadOnlyList<ObservationRow>> ListObservationsAsync(Guid recordId, CancellationToken ct);
    /// <summary>Insert or update; unchanged rows are not touched (so append-only triggers never fire for them).</summary>
    Task UpsertEntryAsync(EntryRow row, CancellationToken ct);
    /// <summary>Insert or update by (entry, field path); unchanged rows are not touched.</summary>
    Task UpsertFieldAsync(FieldRow row, CancellationToken ct);
    Task InsertObservationAsync(ObservationRow row, CancellationToken ct);

    Task<StatementRow?> GetStatementAsync(Guid merchantId, Guid id, CancellationToken ct);
    Task<IReadOnlyList<StatementRow>> ListStatementsAsync(Guid merchantId, Guid partyId, CancellationToken ct);
    Task InsertStatementAsync(StatementRow row, CancellationToken ct);
    Task UpdateStatementAsync(StatementRow row, CancellationToken ct);

    Task InsertEventAsync(EventRow row, CancellationToken ct);
    Task<IReadOnlyList<EventRow>> ListEventsAsync(Guid? merchantId, Guid? aggregateId, int limit, CancellationToken ct);
}
