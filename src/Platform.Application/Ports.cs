using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Application;

/// <summary>UTC now and the merchant business date "today" (Asia/Damascus by default).</summary>
public interface IClock
{
    DateTimeOffset Now { get; }
    BusinessDate Today { get; }
}

/// <summary>Opens one unit of work. Everything done through a session is committed together or not at all.</summary>
public interface IPlatformStore
{
    Task<IStoreSession> BeginAsync(UserId? actor, CancellationToken ct = default);
}

public sealed record PartyBalanceRow(PartyId PartyId, CurrencyCode Currency, decimal Balance);

public sealed record AuditEntry(Guid Id, MerchantId? MerchantId, string EventType, Guid AggregateId, string Payload, DateTimeOffset OccurredAt, UserId? Actor);

/// <summary>
/// One database transaction. Add/Update persist an aggregate and append its pending domain events (outbox + audit).
/// Disposing without <see cref="CommitAsync"/> rolls everything back.
/// </summary>
public interface IStoreSession : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct = default);

    // Identity
    Task<AppUser?> FindUserByEmailAsync(string email, CancellationToken ct = default);
    Task<AppUser?> GetUserAsync(UserId id, CancellationToken ct = default);
    Task<int> CountUsersAsync(CancellationToken ct = default);
    Task AddUserAsync(AppUser user, CancellationToken ct = default);
    Task UpdateUserAsync(AppUser user, CancellationToken ct = default);

    // Tenancy
    Task<Merchant?> GetMerchantAsync(MerchantId id, CancellationToken ct = default);
    Task<IReadOnlyList<Merchant>> ListMerchantsAsync(CancellationToken ct = default);
    Task AddMerchantAsync(Merchant merchant, CancellationToken ct = default);
    Task UpdateMerchantAsync(Merchant merchant, CancellationToken ct = default);

    // Parties
    Task<Party?> GetPartyAsync(MerchantId merchantId, PartyId id, CancellationToken ct = default);
    Task<IReadOnlyList<Party>> ListPartiesAsync(MerchantId merchantId, CancellationToken ct = default);
    /// <summary>Serializes ledger work on one party (row lock until commit).</summary>
    Task LockPartyAsync(MerchantId merchantId, PartyId id, CancellationToken ct = default);
    Task AddPartyAsync(Party party, CancellationToken ct = default);
    Task UpdatePartyAsync(Party party, CancellationToken ct = default);
    Task<IReadOnlyList<PartyBalanceRow>> ListBalancesAsync(MerchantId merchantId, CancellationToken ct = default);

    // Rates (global, not merchant-owned)
    Task<ExchangeRateQuote?> GetQuoteAsync(RateQuoteId id, CancellationToken ct = default);
    Task<IReadOnlyList<ExchangeRateQuote>> ListQuotesAsync(CurrencyPair? pair, bool activeOnly, int limit, CancellationToken ct = default);
    Task AddQuoteAsync(ExchangeRateQuote quote, CancellationToken ct = default);
    Task UpdateQuoteAsync(ExchangeRateQuote quote, CancellationToken ct = default);

    // Ledger
    Task<AccountTransaction?> GetTransactionAsync(MerchantId merchantId, TransactionId id, CancellationToken ct = default);
    Task<AccountTransaction?> FindTransactionByKeyAsync(MerchantId merchantId, IdempotencyKey key, CancellationToken ct = default);
    Task<IReadOnlyList<AccountTransaction>> ListPartyTransactionsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default);
    Task AddTransactionAsync(AccountTransaction transaction, CancellationToken ct = default);
    Task UpdateTransactionAsync(AccountTransaction transaction, CancellationToken ct = default);
    Task DeleteTransactionAsync(AccountTransaction transaction, CancellationToken ct = default);

    Task<CurrencyConversion?> GetConversionAsync(MerchantId merchantId, ConversionId id, CancellationToken ct = default);
    Task<CurrencyConversion?> FindConversionByKeyAsync(MerchantId merchantId, IdempotencyKey key, CancellationToken ct = default);
    Task<IReadOnlyList<CurrencyConversion>> ListPartyConversionsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default);
    /// <summary>Inserts the conversion and both legs.</summary>
    Task AddConversionAsync(CurrencyConversion conversion, CancellationToken ct = default);
    /// <summary>Updates the conversion and both legs.</summary>
    Task UpdateConversionAsync(CurrencyConversion conversion, CancellationToken ct = default);

    // Documents
    Task<Document?> GetDocumentAsync(DocumentId id, CancellationToken ct = default);
    Task<IReadOnlyList<Document>> ListDocumentsAsync(DocumentStatus? status, MerchantId? merchantId, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<DocumentId>> FindDocumentsByHashAsync(Sha256Hash hash, CancellationToken ct = default);
    Task AddDocumentAsync(Document document, CancellationToken ct = default);
    Task UpdateDocumentAsync(Document document, CancellationToken ct = default);
    Task AddProcessingRunAsync(ProcessingRun run, MerchantId merchantId, CancellationToken ct = default);
    Task<IReadOnlyList<ProcessingRun>> ListProcessingRunsAsync(DocumentId documentId, CancellationToken ct = default);
    Task<ExtractionRecord?> GetCurrentExtractionAsync(DocumentId documentId, CancellationToken ct = default);
    /// <summary>Persists a new version; the previous current version (if passed) is updated first (one current per document).</summary>
    Task AddExtractionAsync(ExtractionRecord record, ExtractionRecord? previous, CancellationToken ct = default);
    Task UpdateExtractionAsync(ExtractionRecord record, CancellationToken ct = default);
    Task<IReadOnlyList<TransactionId>> ListTransactionsOfDocumentAsync(MerchantId merchantId, DocumentId documentId, CancellationToken ct = default);

    // Statements
    Task<GeneratedStatement?> GetStatementAsync(MerchantId merchantId, StatementId id, CancellationToken ct = default);
    Task<IReadOnlyList<GeneratedStatement>> ListStatementsAsync(MerchantId merchantId, PartyId partyId, CancellationToken ct = default);
    Task AddStatementAsync(GeneratedStatement statement, CancellationToken ct = default);
    Task UpdateStatementAsync(GeneratedStatement statement, CancellationToken ct = default);

    // Audit
    Task<IReadOnlyList<AuditEntry>> ListEventsAsync(MerchantId? merchantId, Guid? aggregateId, int limit, CancellationToken ct = default);
}

/// <summary>Evidence files: written once, never replaced (X01).</summary>
public interface IFileStorage
{
    Task SaveAsync(string key, Stream content, CancellationToken ct = default);
    Task<Stream?> OpenAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}

public interface IStatementExcelWriter
{
    byte[] Write(StatementView statement);
}

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string hash, string password);
}

/// <summary>Configuration the use cases need. SYP decimals are system-wide (open question G1).</summary>
public sealed record PlatformOptions(CurrencyRegistry Currencies, long MaxUploadBytes = 20 * 1024 * 1024);
