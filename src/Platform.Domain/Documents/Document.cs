using Platform.Domain.SharedKernel;

namespace Platform.Domain.Documents;

public enum DocumentStatus
{
    Received = 1,
    Unassigned = 2,
    Assigned = 3,
    Processing = 4,
    Failed = 5,
    AwaitingReview = 6,
    InReview = 7,
    Approved = 8,
    Rejected = 9,
    Cancelled = 10,
}

public enum DocumentCategory
{
    LedgerPage = 1,
    SalesInvoice = 2,
    PurchaseInvoice = 3,
    PaymentReceipt = 4,
    AccountSummary = 5,
    HandwrittenNote = 6,
    Other = 7,
    Unknown = 8,
}

public enum ClassifiedBy
{
    Model = 1,
    Accountant = 2,
}

public enum DocumentAssetKind
{
    Original = 1,
    Deskewed = 2,
    Enhanced = 3,
    Cropped = 4,
    Thumbnail = 5,
}

/// <summary>The evidence file as received. Immutable after receipt (X01): no setters, no replacement method.</summary>
public sealed record OriginalFile
{
    public string StorageKey { get; }
    public string MimeType { get; }
    public long SizeBytes { get; }
    public Sha256Hash Sha256 { get; }
    public string OriginalFileName { get; }

    public OriginalFile(string storageKey, string mimeType, long sizeBytes, Sha256Hash sha256, string originalFileName)
    {
        StorageKey = Guard.NotBlank(storageKey, "DOC.StorageKeyRequired", "Storage key is required.");
        MimeType = Guard.NotBlank(mimeType, "DOC.MimeRequired", "MIME type is required.");
        Guard.Against(sizeBytes <= 0, "DOC.EmptyFile", "File is empty.");
        Guard.Against(sha256.Value is null, "HASH.Invalid", "SHA-256 is required.");
        SizeBytes = sizeBytes;
        Sha256 = sha256;
        OriginalFileName = Guard.NotBlank(originalFileName, "DOC.FileNameRequired", "Original file name is required.");
    }
}

public sealed record DocumentClassification(DocumentCategory Category, Confidence? Confidence, ClassifiedBy ClassifiedBy);

public sealed record DocumentAsset(DocumentAssetKind Kind, string StorageKey, DateTimeOffset CreatedAt);

public sealed class DocumentPage
{
    private readonly List<DocumentAsset> _assets = [];

    public DocumentPageId Id { get; }
    public int PageNumber { get; }
    public int WidthPx { get; }
    public int HeightPx { get; }
    public int RotationDegrees { get; }
    public IReadOnlyList<DocumentAsset> Assets => _assets.AsReadOnly();

    internal DocumentPage(int pageNumber, int widthPx, int heightPx, int rotationDegrees, string originalAssetKey, DateTimeOffset now)
    {
        Guard.Against(pageNumber < 1, "PAGE.Invalid", "Page numbers start at 1.");
        Guard.Against(widthPx <= 0 || heightPx <= 0, "PAGE.InvalidSize", "Page dimensions must be positive.");
        Guard.Against(rotationDegrees is not (0 or 90 or 180 or 270), "PAGE.InvalidRotation", "Rotation must be 0, 90, 180 or 270.");
        Id = DocumentPageId.New();
        PageNumber = pageNumber;
        WidthPx = widthPx;
        HeightPx = heightPx;
        RotationDegrees = rotationDegrees;
        _assets.Add(new DocumentAsset(DocumentAssetKind.Original,
            Guard.NotBlank(originalAssetKey, "DOC.StorageKeyRequired", "Storage key is required."), Guard.Utc(now)));
    }

    private DocumentPage(DocumentPageId id, int pageNumber, int widthPx, int heightPx, int rotationDegrees, IEnumerable<DocumentAsset> assets)
    {
        (Id, PageNumber, WidthPx, HeightPx, RotationDegrees) = (id, pageNumber, widthPx, heightPx, rotationDegrees);
        _assets.AddRange(assets);
    }

    // Persistence only.
    internal static DocumentPage Restore(DocumentPageId id, int pageNumber, int widthPx, int heightPx, int rotationDegrees,
        IEnumerable<DocumentAsset> assets) => new(id, pageNumber, widthPx, heightPx, rotationDegrees, assets);

    internal void AddAsset(DocumentAssetKind kind, string storageKey, DateTimeOffset now)
    {
        Guard.Against(kind == DocumentAssetKind.Original, "X01.OriginalFileImmutable", "The original page asset cannot be replaced.");
        _assets.Add(new DocumentAsset(kind, Guard.NotBlank(storageKey, "DOC.StorageKeyRequired", "Storage key is required."), Guard.Utc(now)));
    }
}

/// <summary>Allowed lifecycle transitions of an incoming document (X07). Separate from the statement lifecycle.</summary>
public static class DocumentStateMachine
{
    private static readonly IReadOnlyDictionary<DocumentStatus, DocumentStatus[]> Transitions = new Dictionary<DocumentStatus, DocumentStatus[]>
    {
        [DocumentStatus.Received] = [DocumentStatus.Unassigned, DocumentStatus.Assigned, DocumentStatus.Cancelled],
        [DocumentStatus.Unassigned] = [DocumentStatus.Assigned, DocumentStatus.Cancelled],
        [DocumentStatus.Assigned] = [DocumentStatus.Processing, DocumentStatus.Cancelled],
        [DocumentStatus.Processing] = [DocumentStatus.AwaitingReview, DocumentStatus.Failed],
        [DocumentStatus.Failed] = [DocumentStatus.Processing, DocumentStatus.Cancelled],
        [DocumentStatus.AwaitingReview] = [DocumentStatus.InReview, DocumentStatus.Processing],
        [DocumentStatus.InReview] = [DocumentStatus.AwaitingReview, DocumentStatus.Processing, DocumentStatus.Approved, DocumentStatus.Rejected],
        [DocumentStatus.Approved] = [],
        [DocumentStatus.Rejected] = [],
        [DocumentStatus.Cancelled] = [],
    };

    public static bool CanTransition(DocumentStatus from, DocumentStatus to) =>
        Transitions.TryGetValue(from, out var targets) && targets.Contains(to);

    public static void EnsureCanTransition(DocumentStatus from, DocumentStatus to) =>
        Guard.Against(!CanTransition(from, to), "X07.InvalidTransition", $"Document cannot move from {from} to {to}.");

    public static IReadOnlyCollection<DocumentStatus> AllowedFrom(DocumentStatus from) =>
        Transitions.TryGetValue(from, out var targets) ? targets : [];
}

public sealed class Document : AggregateRoot<DocumentId>
{
    private readonly List<DocumentPage> _pages = [];

    public MerchantId? MerchantId { get; private set; }
    public OriginalFile OriginalFile { get; private init; } = null!;
    public DocumentClassification Classification { get; private set; } = new(DocumentCategory.Unknown, null, ClassifiedBy.Model);
    public DocumentStatus Status { get; private set; }
    public bool DuplicateSuspected { get; private set; }
    public DocumentId? DuplicateOf { get; private set; }
    public IReadOnlyList<DocumentPage> Pages => _pages.AsReadOnly();
    public BusinessDate? DocumentDate { get; private set; }
    public DateTimeOffset ReceivedAt { get; private init; }
    public string SourceChannel { get; private init; } = "";
    public UserId UploadedBy { get; private init; }
    public string? ClosingReason { get; private set; }

    private Document() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static Document Restore(DocumentId id, MerchantId? merchantId, OriginalFile file, DocumentClassification classification,
        DocumentStatus status, bool duplicateSuspected, DocumentId? duplicateOf, IEnumerable<DocumentPage> pages, BusinessDate? documentDate,
        DateTimeOffset receivedAt, string sourceChannel, UserId uploadedBy, string? closingReason)
    {
        var document = new Document
        {
            Id = id, MerchantId = merchantId, OriginalFile = file, Classification = classification, Status = status,
            DuplicateSuspected = duplicateSuspected, DuplicateOf = duplicateOf, DocumentDate = documentDate, ReceivedAt = receivedAt,
            SourceChannel = sourceChannel, UploadedBy = uploadedBy, ClosingReason = closingReason,
        };
        document._pages.AddRange(pages.OrderBy(p => p.PageNumber));
        return document;
    }

    public static Document Receive(OriginalFile file, string sourceChannel, UserId uploadedBy, DateTimeOffset now)
    {
        var document = new Document
        {
            Id = DocumentId.New(),
            OriginalFile = file,
            Status = DocumentStatus.Received,
            ReceivedAt = Guard.Utc(now),
            SourceChannel = Guard.NotBlank(sourceChannel, "DOC.ChannelRequired", "Source channel is required."),
            UploadedBy = uploadedBy,
        };
        document.Raise(new DocumentReceived(document.Id, file.Sha256, document.ReceivedAt));
        return document;
    }

    public void MarkUnassigned(DateTimeOffset now) => MoveTo(DocumentStatus.Unassigned, now);

    public void AssignTo(MerchantId merchantId, DateTimeOffset now)
    {
        MoveTo(DocumentStatus.Assigned, now);
        MerchantId = merchantId;
        Raise(new DocumentAssigned(Id, merchantId, Guard.Utc(now)));
    }

    public void Classify(DocumentCategory category, Confidence? confidence, ClassifiedBy by)
    {
        Guard.Against(!Enum.IsDefined(category), "DOC.UnknownCategory", "Unknown category.");
        Classification = new DocumentClassification(category, confidence, by);
    }

    public void SetDocumentDate(BusinessDate? date) => DocumentDate = date;

    public DocumentPage AddPage(int widthPx, int heightPx, int rotationDegrees, string originalAssetKey, DateTimeOffset now)
    {
        EnsureOpen();
        var page = new DocumentPage(_pages.Count + 1, widthPx, heightPx, rotationDegrees, originalAssetKey, now);
        _pages.Add(page);
        return page;
    }

    public void AddPageAsset(int pageNumber, DocumentAssetKind kind, string storageKey, DateTimeOffset now)
    {
        EnsureOpen();
        var page = _pages.FirstOrDefault(p => p.PageNumber == pageNumber)
                   ?? throw new DomainException(new("PAGE.NotFound", $"Page {pageNumber} does not exist."));
        page.AddAsset(kind, storageKey, now);
    }

    public void FlagDuplicate(DocumentId duplicateOf, DateTimeOffset now)
    {
        Guard.Against(duplicateOf == Id, "DOC.SelfDuplicate", "A document cannot duplicate itself.");
        DuplicateSuspected = true;
        DuplicateOf = duplicateOf;
        Raise(new DuplicateSuspected(Id, duplicateOf, Guard.Utc(now)));
    }

    /// <summary>The accountant decides: not a duplicate (clear the flag) or a duplicate (cancel the document).</summary>
    public void ResolveDuplicate(bool isDuplicate, DateTimeOffset now)
    {
        Guard.Against(!DuplicateSuspected, "DOC.NoDuplicateFlag", "The document is not flagged as a duplicate.");
        DuplicateSuspected = false;
        if (isDuplicate) Cancel("Duplicate document", now);
        else DuplicateOf = null;
    }

    /// <summary>X02: no processing without an assigned merchant.</summary>
    public void StartProcessing(DateTimeOffset now)
    {
        Guard.Against(MerchantId is null, "X02.NoMerchant", "Assign the document to a merchant before processing.");
        MoveTo(DocumentStatus.Processing, now);
    }

    public void ProcessingSucceeded(DateTimeOffset now) => MoveTo(DocumentStatus.AwaitingReview, now);

    public void ProcessingFailed(DateTimeOffset now) => MoveTo(DocumentStatus.Failed, now);

    public void StartReview(DateTimeOffset now) => MoveTo(DocumentStatus.InReview, now);

    public void PauseReview(DateTimeOffset now) => MoveTo(DocumentStatus.AwaitingReview, now);

    /// <param name="unresolvedEntryCount">Extracted entries of the current extraction not yet approved, rejected or ignored.</param>
    public void Approve(int unresolvedEntryCount, DateTimeOffset now)
    {
        Guard.Against(DuplicateSuspected, "DOC.DuplicateUnresolved", "Resolve the duplicate flag before approving.");
        Guard.Against(unresolvedEntryCount > 0, "DOC.EntriesUnresolved", "Every extracted entry must be approved, rejected or ignored.");
        MoveTo(DocumentStatus.Approved, now);
    }

    public void Reject(string reason, DateTimeOffset now)
    {
        var why = Guard.NotBlank(reason, "DOC.ReasonRequired", "A reason is required.");
        MoveTo(DocumentStatus.Rejected, now);
        ClosingReason = why;
    }

    public void Cancel(string reason, DateTimeOffset now)
    {
        var why = Guard.NotBlank(reason, "DOC.ReasonRequired", "A reason is required.");
        MoveTo(DocumentStatus.Cancelled, now);
        ClosingReason = why;
    }

    private void MoveTo(DocumentStatus target, DateTimeOffset now)
    {
        DocumentStateMachine.EnsureCanTransition(Status, target);
        var previous = Status;
        Status = target;
        Raise(new DocumentStatusChanged(Id, previous, target, Guard.Utc(now)));
    }

    private void EnsureOpen() =>
        Guard.Against(Status is DocumentStatus.Approved or DocumentStatus.Rejected or DocumentStatus.Cancelled,
            "DOC.Closed", "The document is closed.");
}

/// <summary>One processing attempt with the versions of everything that produced it.</summary>
public sealed class ProcessingRun : AggregateRoot<ProcessingRunId>
{
    private readonly List<ProcessingStage> _stages = [];

    public DocumentId DocumentId { get; private init; }
    public string PipelineVersion { get; private init; } = "";
    public string? OcrProvider { get; private init; }
    public string? Model { get; private init; }
    public string? PromptVersion { get; private init; }
    public IReadOnlyList<ProcessingStage> Stages => _stages.AsReadOnly();
    public DateTimeOffset StartedAt { get; private init; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public bool? Succeeded { get; private set; }

    private ProcessingRun() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static ProcessingRun Restore(ProcessingRunId id, DocumentId documentId, string pipelineVersion, string? ocrProvider, string? model,
        string? promptVersion, IEnumerable<ProcessingStage> stages, DateTimeOffset startedAt, DateTimeOffset? completedAt, bool? succeeded)
    {
        var run = new ProcessingRun
        {
            Id = id, DocumentId = documentId, PipelineVersion = pipelineVersion, OcrProvider = ocrProvider, Model = model,
            PromptVersion = promptVersion, StartedAt = startedAt, CompletedAt = completedAt, Succeeded = succeeded,
        };
        run._stages.AddRange(stages);
        return run;
    }

    public static ProcessingRun Start(DocumentId documentId, string pipelineVersion, string? ocrProvider, string? model,
        string? promptVersion, DateTimeOffset now) =>
        new()
        {
            Id = ProcessingRunId.New(),
            DocumentId = documentId,
            PipelineVersion = Guard.NotBlank(pipelineVersion, "RUN.VersionRequired", "Pipeline version is required."),
            OcrProvider = ocrProvider,
            Model = model,
            PromptVersion = promptVersion,
            StartedAt = Guard.Utc(now),
        };

    public void RecordStage(string stage, bool succeeded, string? error, DateTimeOffset startedAt, DateTimeOffset endedAt)
    {
        Guard.Against(CompletedAt is not null, "RUN.Completed", "The run is already completed.");
        Guard.Against(!succeeded && string.IsNullOrWhiteSpace(error), "RUN.ErrorRequired", "A failed stage needs an error.");
        _stages.Add(new ProcessingStage(Guard.NotBlank(stage, "RUN.StageRequired", "Stage name is required."),
            succeeded, error, Guard.Utc(startedAt), Guard.Utc(endedAt)));
    }

    public void Complete(bool succeeded, DateTimeOffset now)
    {
        Guard.Against(CompletedAt is not null, "RUN.Completed", "The run is already completed.");
        Succeeded = succeeded;
        CompletedAt = Guard.Utc(now);
    }
}

public sealed record ProcessingStage(string Stage, bool Succeeded, string? Error, DateTimeOffset StartedAt, DateTimeOffset EndedAt);

public sealed record DocumentReceived(DocumentId DocumentId, Sha256Hash Sha256, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record DocumentAssigned(DocumentId DocumentId, MerchantId MerchantId, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record DocumentStatusChanged(DocumentId DocumentId, DocumentStatus From, DocumentStatus To, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record DuplicateSuspected(DocumentId DocumentId, DocumentId DuplicateOf, DateTimeOffset OccurredAt) : IDomainEvent;
