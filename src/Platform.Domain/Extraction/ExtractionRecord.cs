using System.Globalization;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Extraction;

public enum RiskLevel
{
    Low = 1,
    Medium = 2,
    High = 3,
}

public enum EntryResolution
{
    Pending = 1,
    Approved = 2,
    Rejected = 3,
    Ignored = 4,
}

public static class FieldPaths
{
    public const string Party = "party";
    public const string Amount = "amount";
    public const string Currency = "currency";
    public const string Direction = "direction";
    public const string Type = "type";
    public const string Date = "date";
    public const string Description = "description";

    /// <summary>High for money, currency, direction and party; Medium for date and type; Low otherwise.</summary>
    public static RiskLevel RiskOf(string fieldPath) => fieldPath switch
    {
        Amount or Currency or Direction or Party => RiskLevel.High,
        Date or Type => RiskLevel.Medium,
        _ => RiskLevel.Low,
    };
}

/// <summary>Three separate values per field (X03): what the model read, what the accountant corrected, what was approved.</summary>
public sealed class ExtractedField
{
    public string FieldPath { get; }
    public string? ExtractedValue { get; }
    public string? CorrectedValue { get; private set; }
    public string? ApprovedValue { get; private set; }
    public BoundingBox? BoundingBox { get; }
    public Confidence? Confidence { get; }
    public RiskLevel RiskLevel { get; }
    public bool IsConfirmed { get; private set; }
    public UserId? ReviewedBy { get; private set; }
    public DateTimeOffset? ReviewedAt { get; private set; }

    public ExtractedField(string fieldPath, string? extractedValue, BoundingBox? boundingBox = null, Confidence? confidence = null)
    {
        FieldPath = Guard.NotBlank(fieldPath, "FIELD.PathRequired", "Field path is required.");
        ExtractedValue = extractedValue;
        BoundingBox = boundingBox;
        Confidence = confidence;
        RiskLevel = FieldPaths.RiskOf(FieldPath);
    }

    private ExtractedField(string fieldPath, string? extractedValue, string? correctedValue, string? approvedValue, BoundingBox? boundingBox,
        Confidence? confidence, RiskLevel riskLevel, bool isConfirmed, UserId? reviewedBy, DateTimeOffset? reviewedAt)
    {
        (FieldPath, ExtractedValue, CorrectedValue, ApprovedValue, BoundingBox, Confidence, RiskLevel) =
            (fieldPath, extractedValue, correctedValue, approvedValue, boundingBox, confidence, riskLevel);
        (IsConfirmed, ReviewedBy, ReviewedAt) = (isConfirmed, reviewedBy, reviewedAt);
    }

    // Persistence only.
    internal static ExtractedField Restore(string fieldPath, string? extractedValue, string? correctedValue, string? approvedValue,
        BoundingBox? boundingBox, Confidence? confidence, RiskLevel riskLevel, bool isConfirmed, UserId? reviewedBy, DateTimeOffset? reviewedAt) =>
        new(fieldPath, extractedValue, correctedValue, approvedValue, boundingBox, confidence, riskLevel, isConfirmed, reviewedBy, reviewedAt);

    public string? EffectiveValue => CorrectedValue ?? ExtractedValue;

    /// <summary>The accountant replaces the value. The extracted value is never overwritten.</summary>
    internal void Correct(string? value, UserId by, DateTimeOffset now)
    {
        CorrectedValue = value;
        MarkReviewed(by, now);
    }

    /// <summary>The accountant confirms the extracted (or corrected) value as is.</summary>
    internal void Confirm(UserId by, DateTimeOffset now) => MarkReviewed(by, now);

    internal void Freeze() => ApprovedValue = EffectiveValue;

    /// <summary>The underlying value changed (e.g. a different party matched): the accountant must confirm again.</summary>
    internal void ResetConfirmation()
    {
        IsConfirmed = false;
        ReviewedBy = null;
        ReviewedAt = null;
    }

    private void MarkReviewed(UserId by, DateTimeOffset now)
    {
        Guard.Actor(by);
        IsConfirmed = true;
        ReviewedBy = by;
        ReviewedAt = Guard.Utc(now);
    }
}

public sealed record ExtractedInvoiceItem(string Description, decimal? Quantity, string? Unit, decimal? UnitPrice, decimal? LineTotal);

/// <summary>A proposed transaction read from a document. It is a draft until approved; it is posted at most once (L07).</summary>
public sealed class ExtractedEntry
{
    private readonly Dictionary<string, ExtractedField> _fields = new(StringComparer.Ordinal);
    private readonly List<ExtractedInvoiceItem> _items = [];
    private readonly List<PartyId> _candidates = [];

    public ExtractedEntryId Id { get; }
    public string? PartyNameRaw { get; }
    public PartyId? MatchedPartyId { get; private set; }
    public IReadOnlyList<PartyId> MatchCandidates => _candidates.AsReadOnly();
    public decimal? WrittenBalance { get; }
    public PageReference PageReference { get; }
    public IReadOnlyDictionary<string, ExtractedField> Fields => _fields.AsReadOnly();
    public IReadOnlyList<ExtractedInvoiceItem> Items => _items.AsReadOnly();
    public EntryResolution Resolution { get; private set; } = EntryResolution.Pending;
    public string? ResolutionReason { get; private set; }
    public TransactionId? PostedTransactionId { get; private set; }
    public ObservationId? CreatedFromObservationId { get; private init; }
    public UserId? CreatedManuallyBy { get; private init; }

    public ExtractedEntry(string? partyNameRaw, PageReference pageReference, IEnumerable<ExtractedField> fields,
        decimal? writtenBalance = null, IEnumerable<ExtractedInvoiceItem>? items = null)
    {
        Id = ExtractedEntryId.New();
        PartyNameRaw = string.IsNullOrWhiteSpace(partyNameRaw) ? null : partyNameRaw.Trim();
        PageReference = pageReference;
        WrittenBalance = writtenBalance;
        foreach (var field in fields)
        {
            Guard.Against(!_fields.TryAdd(field.FieldPath, field), "FIELD.Duplicate", $"Field '{field.FieldPath}' appears twice.");
        }
        foreach (var path in new[] { FieldPaths.Party, FieldPaths.Amount, FieldPaths.Currency, FieldPaths.Direction, FieldPaths.Type, FieldPaths.Date })
        {
            if (!_fields.ContainsKey(path)) _fields[path] = new ExtractedField(path, path == FieldPaths.Party ? PartyNameRaw : null);
        }
        if (items is not null) _items.AddRange(items);
    }

    private ExtractedEntry(ExtractedEntryId id, string? partyNameRaw, PageReference pageReference, decimal? writtenBalance)
    {
        (Id, PartyNameRaw, PageReference, WrittenBalance) = (id, partyNameRaw, pageReference, writtenBalance);
    }

    /// <summary>A stored entry as plain values, for <see cref="Restore"/>.</summary>
    internal sealed record State(ExtractedEntryId Id, string? PartyNameRaw, PartyId? MatchedPartyId, IReadOnlyList<PartyId> MatchCandidates,
        decimal? WrittenBalance, PageReference PageReference, IReadOnlyList<ExtractedField> Fields, IReadOnlyList<ExtractedInvoiceItem> Items,
        EntryResolution Resolution, string? ResolutionReason, TransactionId? PostedTransactionId, ObservationId? CreatedFromObservationId,
        UserId? CreatedManuallyBy);

    // Persistence only.
    internal static ExtractedEntry Restore(State s)
    {
        var entry = new ExtractedEntry(s.Id, s.PartyNameRaw, s.PageReference, s.WrittenBalance)
        {
            MatchedPartyId = s.MatchedPartyId, Resolution = s.Resolution, ResolutionReason = s.ResolutionReason,
            PostedTransactionId = s.PostedTransactionId, CreatedFromObservationId = s.CreatedFromObservationId,
            CreatedManuallyBy = s.CreatedManuallyBy,
        };
        foreach (var field in s.Fields) entry._fields[field.FieldPath] = field;
        entry._items.AddRange(s.Items);
        entry._candidates.AddRange(s.MatchCandidates);
        return entry;
    }

    public bool IsResolved => Resolution != EntryResolution.Pending;

    /// <summary>X05: link automatically only when there is exactly one candidate. The party field still needs confirmation (High).</summary>
    public void ApplyMatchCandidates(IReadOnlyCollection<PartyId> candidates)
    {
        EnsurePending();
        _candidates.Clear();
        _candidates.AddRange(candidates.Distinct());
        var matched = _candidates.Count == 1 ? _candidates[0] : (PartyId?)null;
        if (matched != MatchedPartyId) _fields[FieldPaths.Party].ResetConfirmation();
        MatchedPartyId = matched;
    }

    public void ConfirmParty(PartyId partyId, UserId by, DateTimeOffset now)
    {
        EnsurePending();
        Guard.Actor(by);
        MatchedPartyId = partyId;
        _fields[FieldPaths.Party].Confirm(by, now);
    }

    public void CorrectField(string fieldPath, string? value, UserId by, DateTimeOffset now)
    {
        EnsurePending();
        Guard.Against(fieldPath == FieldPaths.Party, "FIELD.UseConfirmParty", "Use ConfirmParty to set the party.");
        Field(fieldPath).Correct(value, by, now);
    }

    public void ConfirmField(string fieldPath, UserId by, DateTimeOffset now)
    {
        EnsurePending();
        Guard.Against(fieldPath == FieldPaths.Party && MatchedPartyId is null, "X05.PartyNotMatched",
            "Choose the party before confirming it.");
        Field(fieldPath).Confirm(by, now);
    }

    /// <summary>X04: every High-risk field must be confirmed by the accountant, whatever the confidence.</summary>
    internal void Approve()
    {
        EnsurePending();
        var unconfirmed = _fields.Values.Where(f => f.RiskLevel == RiskLevel.High && !f.IsConfirmed).Select(f => f.FieldPath).ToList();
        Guard.Against(unconfirmed.Count > 0, "X04.HighRiskFieldUnconfirmed",
            $"Confirm these fields before approval: {string.Join(", ", unconfirmed)}.");
        Guard.Against(MatchedPartyId is null, "X05.PartyNotMatched", "Choose the party before approval.");
        _ = ToProposal(); // validates that every value parses
        foreach (var field in _fields.Values) field.Freeze();
        Resolution = EntryResolution.Approved;
    }

    internal void Reject(string reason)
    {
        EnsurePending();
        ResolutionReason = Guard.NotBlank(reason, "ENTRY.ReasonRequired", "A rejection reason is required.");
        Resolution = EntryResolution.Rejected;
    }

    internal void Ignore()
    {
        EnsurePending();
        Resolution = EntryResolution.Ignored;
    }

    /// <summary>L07: an approved entry is posted exactly once.</summary>
    internal void MarkPosted(TransactionId transactionId)
    {
        Guard.Against(Resolution != EntryResolution.Approved, "L07.NotApproved", "Only an approved entry can be posted.");
        Guard.Against(PostedTransactionId is not null, "L07.AlreadyPosted", "This extracted entry was already posted.");
        PostedTransactionId = transactionId;
    }

    /// <summary>Typed values for drafting the transaction. Uses approved values once approved, effective values before.</summary>
    public TransactionProposal ToProposal()
    {
        string? Value(string path) => Resolution == EntryResolution.Approved ? _fields[path].ApprovedValue : _fields[path].EffectiveValue;

        var amount = ParseDecimal(Value(FieldPaths.Amount), FieldPaths.Amount);
        var currency = ParseEnum<CurrencyCode>(Value(FieldPaths.Currency), FieldPaths.Currency);
        var type = ParseEnum<TransactionType>(Value(FieldPaths.Type), FieldPaths.Type);
        Guard.Against(TransactionTypeRules.IsSystemOnly(type), "ENTRY.InvalidType", $"{type} cannot be extracted.");
        var direction = ParseEnum<EntryDirection>(Value(FieldPaths.Direction), FieldPaths.Direction);
        var dateText = Value(FieldPaths.Date);
        Guard.Against(!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date),
            "ENTRY.InvalidValue", "Field 'date' must be yyyy-MM-dd.");
        _fields.TryGetValue(FieldPaths.Description, out var description);
        return new TransactionProposal(Id, MatchedPartyId, type, direction, new Money(amount, currency), new BusinessDate(date),
            Resolution == EntryResolution.Approved ? description?.ApprovedValue : description?.EffectiveValue,
            PageReference.DocumentId);
    }

    internal static ExtractedEntry FromObservation(Observation observation, UserId accountant)
    {
        var fields = new List<ExtractedField>();
        if (observation.Amount is { } amount)
        {
            fields.Add(new ExtractedField(FieldPaths.Amount, amount.ToString(CultureInfo.InvariantCulture)));
        }
        if (observation.Currency is { } currency) fields.Add(new ExtractedField(FieldPaths.Currency, currency.ToString()));
        fields.Add(new ExtractedField(FieldPaths.Description, observation.Text));
        return new ExtractedEntry(null, observation.PageReference, fields)
        {
            CreatedFromObservationId = observation.Id,
            CreatedManuallyBy = accountant,
        };
    }

    private ExtractedField Field(string path) =>
        _fields.TryGetValue(path, out var field)
            ? field
            : throw new DomainException(new("FIELD.NotFound", $"Field '{path}' does not exist."));

    private void EnsurePending() =>
        Guard.Against(Resolution != EntryResolution.Pending, "ENTRY.Resolved", "This entry is already resolved.");

    private static decimal ParseDecimal(string? value, string path)
    {
        Guard.Against(!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result),
            "ENTRY.InvalidValue", $"Field '{path}' is not a number.");
        return result;
    }

    private static T ParseEnum<T>(string? value, string path) where T : struct, Enum
    {
        Guard.Against(!Enum.TryParse<T>(value, ignoreCase: false, out var result) || !Enum.IsDefined(result) || int.TryParse(value, out _),
            "ENTRY.InvalidValue", $"Field '{path}' has an invalid value.");
        return result;
    }
}

/// <summary>Typed draft values for the Application layer to build a <see cref="NewTransaction"/>.</summary>
public sealed record TransactionProposal(
    ExtractedEntryId SourceEntryId,
    PartyId? PartyId,
    TransactionType Type,
    EntryDirection Direction,
    Money Amount,
    BusinessDate Date,
    string? Description,
    DocumentId SupportingDocument);

/// <summary>Uncertain text from notes. It is never posted; it becomes a draft only when the accountant creates one (X06).</summary>
public sealed record Observation
{
    public ObservationId Id { get; private init; }
    public string Text { get; }
    public string? ProbableMeaning { get; }
    public decimal? Amount { get; }
    public CurrencyCode? Currency { get; }
    public PageReference PageReference { get; }

    public Observation(string text, PageReference pageReference, string? probableMeaning = null, decimal? amount = null, CurrencyCode? currency = null)
    {
        Id = ObservationId.New();
        Text = Guard.NotBlank(text, "OBS.TextRequired", "Observation text is required.");
        PageReference = pageReference;
        ProbableMeaning = probableMeaning;
        Amount = amount;
        Currency = currency;
    }

    // Persistence only.
    internal static Observation Restore(ObservationId id, string text, PageReference pageReference, string? probableMeaning, decimal? amount,
        CurrencyCode? currency) =>
        new(text, pageReference, probableMeaning, amount, currency) { Id = id };
}

/// <summary>The result of one processing run. Versions only grow; previous versions are kept. One version per document is current.</summary>
public sealed class ExtractionRecord : AggregateRoot<ExtractionRecordId>
{
    private readonly List<ExtractedEntry> _entries = [];
    private readonly List<Observation> _observations = [];

    public DocumentId DocumentId { get; private init; }
    public MerchantId MerchantId { get; private init; }
    public ProcessingRunId ProcessingRunId { get; private init; }
    public int Version { get; private init; }
    public bool IsCurrent { get; private set; }
    public DateTimeOffset CreatedAt { get; private init; }
    public IReadOnlyList<ExtractedEntry> Entries => _entries.AsReadOnly();
    public IReadOnlyList<Observation> Observations => _observations.AsReadOnly();

    private ExtractionRecord() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static ExtractionRecord Restore(ExtractionRecordId id, DocumentId documentId, MerchantId merchantId, ProcessingRunId runId,
        int version, bool isCurrent, DateTimeOffset createdAt, IEnumerable<ExtractedEntry> entries, IEnumerable<Observation> observations)
    {
        var record = new ExtractionRecord
        {
            Id = id, DocumentId = documentId, MerchantId = merchantId, ProcessingRunId = runId, Version = version, IsCurrent = isCurrent,
            CreatedAt = createdAt,
        };
        record._entries.AddRange(entries);
        record._observations.AddRange(observations);
        return record;
    }

    /// <param name="previousCurrent">The document's current version, if any. It stops being current.</param>
    public static ExtractionRecord CreateNext(DocumentId documentId, MerchantId merchantId, ProcessingRunId runId,
        ExtractionRecord? previousCurrent, IEnumerable<ExtractedEntry> entries, IEnumerable<Observation> observations, DateTimeOffset now)
    {
        if (previousCurrent is not null)
        {
            Guard.Against(previousCurrent.DocumentId != documentId, "EXT.OtherDocument", "Previous version belongs to another document.");
            Guard.Against(!previousCurrent.IsCurrent, "EXT.NotCurrent", "Pass the current version.");
            // L07: new versions get new entry ids, so reprocessing after approval could post the same paper line twice.
            Guard.Against(previousCurrent._entries.Any(e => e.Resolution == EntryResolution.Approved), "L07.ReprocessAfterApproval",
                "Entries of this document were already approved, so it cannot be reprocessed; reverse the posted transactions and record corrections manually.");
        }
        var record = new ExtractionRecord
        {
            Id = ExtractionRecordId.New(),
            DocumentId = documentId,
            MerchantId = merchantId,
            ProcessingRunId = runId,
            Version = (previousCurrent?.Version ?? 0) + 1,
            IsCurrent = true,
            CreatedAt = Guard.Utc(now),
        };
        record._entries.AddRange(entries);
        record._observations.AddRange(observations);
        Guard.Against(record._entries.Any(e => e.PageReference.DocumentId != documentId)
                      || record._observations.Any(o => o.PageReference.DocumentId != documentId),
            "EXT.OtherDocument", "Every entry and observation must reference this document.");
        previousCurrent?.MarkSuperseded();
        record.Raise(new ExtractionCompleted(record.Id, merchantId, documentId, record.Version, record._entries.Count, record.CreatedAt));
        return record;
    }

    public int UnresolvedEntryCount => _entries.Count(e => !e.IsResolved);

    public ExtractedEntry Entry(ExtractedEntryId id) =>
        _entries.FirstOrDefault(e => e.Id == id) ?? throw new DomainException(new("ENTRY.NotFound", "Entry not found."));

    public void CorrectField(ExtractedEntryId entryId, string fieldPath, string? value, UserId by, DateTimeOffset now)
    {
        EnsureCurrent();
        var field = Entry(entryId).Fields.TryGetValue(fieldPath, out var f) ? f : null;
        var previous = field?.EffectiveValue;
        Entry(entryId).CorrectField(fieldPath, value, by, now);
        Raise(new ExtractedFieldCorrected(Id, MerchantId, entryId, fieldPath, previous, value, by, Guard.Utc(now)));
    }

    public void ApproveEntry(ExtractedEntryId entryId, UserId by, DateTimeOffset now)
    {
        EnsureCurrent();
        Guard.Actor(by);
        Entry(entryId).Approve();
        Raise(new ExtractedEntryApproved(Id, MerchantId, entryId, by, Guard.Utc(now)));
    }

    public void RejectEntry(ExtractedEntryId entryId, string reason, UserId by, DateTimeOffset now)
    {
        EnsureCurrent();
        Guard.Actor(by);
        Entry(entryId).Reject(reason);
        Raise(new ExtractedEntryRejected(Id, MerchantId, entryId, reason, by, Guard.Utc(now)));
    }

    public void IgnoreEntry(ExtractedEntryId entryId)
    {
        EnsureCurrent();
        Entry(entryId).Ignore();
    }

    /// <summary>
    /// L07: record that the approved entry became this posted transaction. A second call fails.
    /// The transaction must carry exactly the approved values (X04): party, type, direction, amount and date.
    /// </summary>
    public void MarkEntryPosted(ExtractedEntryId entryId, AccountTransaction transaction)
    {
        Guard.Against(transaction.SourceExtractedEntryId != entryId, "L07.SourceMismatch",
            "The transaction was not created from this entry.");
        Guard.Against(transaction.MerchantId != MerchantId, "L01.TransactionOfOtherMerchant", "The transaction belongs to another merchant.");
        var entry = Entry(entryId);
        Guard.Against(entry.Resolution != EntryResolution.Approved, "L07.NotApproved", "Only an approved entry can be posted.");
        Guard.Against(transaction.Status != TransactionStatus.Posted, "L07.TransactionNotPosted",
            "Post the transaction before marking the entry as posted.");
        var approved = entry.ToProposal();
        Guard.Against(!transaction.MatchesProposal(approved.PartyId!.Value, approved.Type, approved.Direction, approved.Amount, approved.Date),
            "X04.TransactionDiffersFromApproval", "The transaction does not carry the approved values.");
        entry.MarkPosted(transaction.Id);
    }

    /// <summary>X06: the only path from an observation towards a transaction is a manual draft entry created by the accountant.</summary>
    public ExtractedEntry CreateEntryFromObservation(ObservationId observationId, UserId accountant)
    {
        EnsureCurrent();
        Guard.Actor(accountant);
        var observation = _observations.FirstOrDefault(o => o.Id == observationId)
                          ?? throw new DomainException(new("OBS.NotFound", "Observation not found."));
        var entry = ExtractedEntry.FromObservation(observation, accountant);
        _entries.Add(entry);
        return entry;
    }

    private void MarkSuperseded() => IsCurrent = false;

    private void EnsureCurrent() =>
        Guard.Against(!IsCurrent, "EXT.NotCurrent", "Only the current extraction version can be reviewed.");
}

public sealed record ExtractionCompleted(ExtractionRecordId RecordId, MerchantId MerchantId, DocumentId DocumentId, int Version, int EntryCount, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record ExtractedFieldCorrected(ExtractionRecordId RecordId, MerchantId MerchantId, ExtractedEntryId EntryId, string FieldPath, string? Previous, string? Current, UserId By, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record ExtractedEntryApproved(ExtractionRecordId RecordId, MerchantId MerchantId, ExtractedEntryId EntryId, UserId By, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record ExtractedEntryRejected(ExtractionRecordId RecordId, MerchantId MerchantId, ExtractedEntryId EntryId, string Reason, UserId By, DateTimeOffset OccurredAt) : IDomainEvent;
