using System.Reflection;
using Platform.Domain.Documents;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class DocumentTests
{
    internal static Document NewDocument() =>
        Document.Receive(new OriginalFile("raw/abc.jpg", "image/jpeg", 1024, new Sha256Hash(new string('a', 64)), "page1.jpg"),
            "upload", F.Accountant, F.Now);

    internal static Document InReview(MerchantId merchant)
    {
        var doc = NewDocument();
        doc.AssignTo(merchant, F.Now);
        doc.StartProcessing(F.Now);
        doc.ProcessingSucceeded(F.Now);
        doc.StartReview(F.Now);
        return doc;
    }

    [Fact]
    public void INV_X01_OriginalFileAndHashNeverChange()
    {
        var doc = NewDocument();
        var original = doc.OriginalFile;

        // No public setter or replacement method exists for the original file or any of its parts.
        var writable = typeof(Document).GetProperty(nameof(Document.OriginalFile))!.SetMethod;
        Assert.True(writable is null || !writable.IsPublic);
        Assert.All(typeof(OriginalFile).GetProperties(), p => Assert.Null(p.SetMethod));
        Assert.DoesNotContain(typeof(Document).GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.GetParameters().Any(p => p.ParameterType == typeof(OriginalFile)));

        doc.AddPage(1000, 1400, 90, "pages/1.jpg", F.Now);
        F.Throws("X01.OriginalFileImmutable", () => doc.AddPageAsset(1, DocumentAssetKind.Original, "pages/1-v2.jpg", F.Now));
        doc.AddPageAsset(1, DocumentAssetKind.Enhanced, "pages/1-enh.jpg", F.Now);
        Assert.Same(original, doc.OriginalFile);
        Assert.Equal(2, doc.Pages[0].Assets.Count);
        F.Throws("HASH.Invalid", () => _ = new OriginalFile("k", "image/png", 1, default, "f.png"));
    }

    [Fact]
    public void INV_X02_NoProcessingWithoutMerchant()
    {
        var doc = NewDocument();
        F.Throws("X02.NoMerchant", () => doc.StartProcessing(F.Now));
        doc.MarkUnassigned(F.Now);
        F.Throws("X02.NoMerchant", () => doc.StartProcessing(F.Now));
        doc.AssignTo(F.Merchant().Id, F.Now);
        doc.StartProcessing(F.Now);
        Assert.Equal(DocumentStatus.Processing, doc.Status);
    }

    public static TheoryData<DocumentStatus, DocumentStatus> AllPairs()
    {
        var data = new TheoryData<DocumentStatus, DocumentStatus>();
        foreach (var from in Enum.GetValues<DocumentStatus>())
            foreach (var to in Enum.GetValues<DocumentStatus>())
                data.Add(from, to);
        return data;
    }

    private static readonly HashSet<(DocumentStatus, DocumentStatus)> Allowed =
    [
        (DocumentStatus.Received, DocumentStatus.Unassigned), (DocumentStatus.Received, DocumentStatus.Assigned),
        (DocumentStatus.Received, DocumentStatus.Cancelled), (DocumentStatus.Unassigned, DocumentStatus.Assigned),
        (DocumentStatus.Unassigned, DocumentStatus.Cancelled), (DocumentStatus.Assigned, DocumentStatus.Processing),
        (DocumentStatus.Assigned, DocumentStatus.Cancelled), (DocumentStatus.Processing, DocumentStatus.AwaitingReview),
        (DocumentStatus.Processing, DocumentStatus.Failed), (DocumentStatus.Failed, DocumentStatus.Processing),
        (DocumentStatus.Failed, DocumentStatus.Cancelled), (DocumentStatus.AwaitingReview, DocumentStatus.InReview),
        (DocumentStatus.AwaitingReview, DocumentStatus.Processing), (DocumentStatus.InReview, DocumentStatus.AwaitingReview),
        (DocumentStatus.InReview, DocumentStatus.Processing), (DocumentStatus.InReview, DocumentStatus.Approved),
        (DocumentStatus.InReview, DocumentStatus.Rejected),
    ];

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void INV_X07_OnlyTransitionsInTheTableAreAccepted(DocumentStatus from, DocumentStatus to)
    {
        var expected = Allowed.Contains((from, to));
        Assert.Equal(expected, DocumentStateMachine.CanTransition(from, to));
        if (!expected) F.Throws("X07.InvalidTransition", () => DocumentStateMachine.EnsureCanTransition(from, to));
    }

    [Fact]
    public void Happy_path_and_duplicate_flag_blocks_approval()
    {
        var doc = InReview(F.Merchant().Id);
        doc.FlagDuplicate(DocumentId.New(), F.Now);
        F.Throws("DOC.DuplicateUnresolved", () => doc.Approve(0, F.Now));
        F.Throws("DOC.EntriesUnresolved", () => { doc.ResolveDuplicate(false, F.Now); doc.Approve(1, F.Now); });
        doc.Approve(0, F.Now);
        Assert.Equal(DocumentStatus.Approved, doc.Status);
        F.Throws("DOC.Closed", () => doc.AddPage(1, 1, 0, "k", F.Now));
        Assert.Contains(doc.DomainEvents, e => e is DocumentStatusChanged { To: DocumentStatus.Approved });
        Assert.Contains(doc.DomainEvents, e => e is DuplicateSuspected);
    }

    [Fact]
    public void Confirmed_duplicate_cancels_the_document()
    {
        var doc = NewDocument();
        doc.FlagDuplicate(DocumentId.New(), F.Now);
        doc.ResolveDuplicate(true, F.Now);
        Assert.Equal(DocumentStatus.Cancelled, doc.Status);
        Assert.False(doc.DuplicateSuspected);
    }

    [Fact]
    public void Processing_run_records_versions_and_stages()
    {
        var run = ProcessingRun.Start(DocumentId.New(), "p-1.0", "ocr-x", "model-y", "prompt-3", F.Now);
        F.Throws("RUN.ErrorRequired", () => run.RecordStage("ocr", false, null, F.Now, F.Now));
        run.RecordStage("ocr", true, null, F.Now, F.Now);
        run.Complete(true, F.Now);
        F.Throws("RUN.Completed", () => run.Complete(true, F.Now));
        Assert.Single(run.Stages);
    }

    [Fact]
    public void Pages_are_numbered_from_one_with_valid_rotation()
    {
        var doc = NewDocument();
        Assert.Equal(1, doc.AddPage(10, 10, 0, "a", F.Now).PageNumber);
        Assert.Equal(2, doc.AddPage(10, 10, 270, "b", F.Now).PageNumber);
        F.Throws("PAGE.InvalidRotation", () => doc.AddPage(10, 10, 45, "c", F.Now));
    }
}
