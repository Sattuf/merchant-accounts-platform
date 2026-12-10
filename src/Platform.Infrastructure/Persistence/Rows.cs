namespace Platform.Infrastructure.Persistence;

// One record per table row, column for column (see db/migrations). Enums are their PostgreSQL labels; json columns are text.

public sealed record UserRow(Guid Id, string Email, string DisplayName, string PasswordHash, string? TotpSecret, string? PendingTotpSecret,
    bool IsActive, bool IsPlatformAdmin, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);

public sealed record MerchantRow(Guid Id, string Name, string DefaultRatePolicy, string ByDirectionOnReceive, string ByDirectionOnPay,
    string DefaultStatementDisplayMode, DateTimeOffset CreatedAt, Guid CreatedBy);

public sealed record PartyRow(Guid Id, Guid MerchantId, string DisplayName, bool IsCustomer, bool IsSupplier, string? RatePolicy,
    string? StatementDisplayMode, DateTimeOffset CreatedAt);

public sealed record PartyAliasRow(Guid Id, Guid MerchantId, Guid PartyId, string Alias, string NormalizedAlias);

public sealed record QuoteRow(Guid Id, string BaseCurrency, string QuoteCurrency, decimal BuyRate, decimal SellRate, DateTimeOffset QuotedAt,
    string Source, Guid EnteredBy, DateTimeOffset EnteredAt, Guid? SupersededBy);

public sealed record TransactionRow(Guid Id, Guid MerchantId, Guid PartyId, string Type, string Direction, decimal Amount, string Currency,
    DateOnly TransactionDate, string? Description, string LinesJson, string Status, string Origin, Guid? SourceExtractedEntryId,
    Guid? ConversionId, Guid? ReversalOfId, Guid? ReversedById, string? ReversalReason, DateTimeOffset RecordedAt, Guid RecordedBy,
    DateTimeOffset? PostedAt, Guid? PostedBy, string IdempotencyKey);

public sealed record TransactionDocumentRow(Guid TransactionId, Guid DocumentId, Guid MerchantId);

public sealed record ConversionRow(Guid Id, Guid MerchantId, Guid PartyId, string Kind, decimal SourceAmount, string SourceCurrency,
    decimal TargetAmount, string TargetCurrency, string? RateSnapshotJson, Guid? RelatedPaymentId, string Description, DateOnly ConversionDate,
    string Status, DateTimeOffset? PostedAt, Guid? PostedBy, DateTimeOffset? ReversedAt, string IdempotencyKey);

public sealed record DocumentRow(Guid Id, Guid? MerchantId, string Status, bool DuplicateSuspected, Guid? DuplicateOf, string StorageKey,
    string MimeType, long SizeBytes, string Sha256, string OriginalFileName, string Category, decimal? CategoryConfidence, string ClassifiedBy,
    DateOnly? DocumentDate, DateTimeOffset ReceivedAt, string SourceChannel, Guid UploadedBy, string? ClosingReason);

public sealed record DocumentPageRow(Guid Id, Guid MerchantId, Guid DocumentId, int PageNumber, int WidthPx, int HeightPx, int RotationDeg);

public sealed record DocumentAssetRow(Guid Id, Guid MerchantId, Guid PageId, string Kind, string StorageKey, DateTimeOffset CreatedAt);

public sealed record ProcessingRunRow(Guid Id, Guid MerchantId, Guid DocumentId, string PipelineVersion, string? OcrProvider, string? Model,
    string? PromptVersion, string StagesJson, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, bool? Succeeded);

public sealed record ExtractionRecordRow(Guid Id, Guid MerchantId, Guid DocumentId, Guid ProcessingRunId, int Version, bool IsCurrent,
    DateTimeOffset CreatedAt);

public sealed record ObservationRow(Guid Id, Guid MerchantId, Guid ExtractionRecordId, string Text, string? ProbableMeaning, decimal? Amount,
    string? Currency, int PageNumber);

public sealed record EntryRow(Guid Id, Guid MerchantId, Guid ExtractionRecordId, string? PartyNameRaw, Guid? MatchedPartyId, Guid[] MatchCandidates,
    decimal? WrittenBalance, int PageNumber, int? LineNumber, string ItemsJson, string Resolution, string? ResolutionReason,
    Guid? PostedTransactionId, Guid? CreatedFromObservationId, Guid? CreatedManuallyBy);

public sealed record FieldRow(Guid Id, Guid MerchantId, Guid ExtractedEntryId, string FieldPath, string? ExtractedValue, string? CorrectedValue,
    string? ApprovedValue, string? BboxJson, decimal? Confidence, string? ConfidenceSource, string RiskLevel, bool IsConfirmed, Guid? ReviewedBy,
    DateTimeOffset? ReviewedAt);

public sealed record StatementRow(Guid Id, Guid MerchantId, Guid PartyId, DateOnly PeriodFrom, DateOnly PeriodTo, string DisplayMode,
    string? ConsolidationCurrency, string SnapshotJson, Guid? LastTransactionIdIncluded, int IncludedTransactionCount, string? PdfStorageKey,
    string? XlsxStorageKey, string Status, DateTimeOffset GeneratedAt, Guid GeneratedBy, DateTimeOffset? DeliveredAt);

public sealed record EventRow(Guid Id, Guid? MerchantId, string EventType, Guid AggregateId, string Payload, DateTimeOffset OccurredAt, Guid? Actor);

public sealed record BalanceRow(Guid PartyId, string Currency, decimal Balance);
