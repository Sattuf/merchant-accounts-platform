using System.Reflection;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class ExtractionTests
{
    private static readonly DocumentId Doc = DocumentId.New();
    private static readonly Confidence VeryHigh = new(0.99m, ConfidenceSource.Model);

    private static ExtractedEntry Entry(string amount = "100", string currency = "USD") =>
        new("أحمد", new PageReference(Doc, 1, 3),
        [
            new ExtractedField(FieldPaths.Amount, amount, new BoundingBox(0.1m, 0.2m, 0.1m, 0.05m), VeryHigh),
            new ExtractedField(FieldPaths.Currency, currency, null, VeryHigh),
            new ExtractedField(FieldPaths.Direction, "Debit", null, VeryHigh),
            new ExtractedField(FieldPaths.Type, "CreditSale", null, VeryHigh),
            new ExtractedField(FieldPaths.Date, "2026-12-09", null, VeryHigh),
            new ExtractedField(FieldPaths.Description, "قماش", null, VeryHigh),
        ], writtenBalance: 100m);

    private static ExtractionRecord Record(Book book, params ExtractedEntry[] entries) =>
        ExtractionRecord.CreateNext(Doc, book.Merchant.Id, ProcessingRunId.New(), null, entries,
            [new Observation("دفع جزء؟", new PageReference(Doc, 1), "ربما دفعة", 20m, CurrencyCode.USD)], F.Now);

    private static void ConfirmHighRisk(ExtractionRecord record, ExtractedEntry entry, PartyId party)
    {
        entry.ConfirmParty(party, F.Accountant, F.Now);
        foreach (var path in new[] { FieldPaths.Amount, FieldPaths.Currency, FieldPaths.Direction })
            entry.ConfirmField(path, F.Accountant, F.Now);
    }

    [Fact]
    public void INV_X03_CorrectionNeverOverwritesExtractedValue()
    {
        var book = new Book();
        var entry = Entry("1OO");   // OCR read the letter O
        var record = Record(book, entry);

        record.CorrectField(entry.Id, FieldPaths.Amount, "100", F.Accountant, F.Now);

        var field = entry.Fields[FieldPaths.Amount];
        Assert.Equal("1OO", field.ExtractedValue);
        Assert.Equal("100", field.CorrectedValue);
        Assert.Equal("100", field.EffectiveValue);
        Assert.Null(field.ApprovedValue);
        Assert.Equal(F.Accountant, field.ReviewedBy);
        Assert.Equal(F.Now, field.ReviewedAt);
        Assert.Contains(record.DomainEvents, e => e is ExtractedFieldCorrected { Previous: "1OO", Current: "100" });
        Assert.Null(typeof(ExtractedField).GetProperty(nameof(ExtractedField.ExtractedValue))!.SetMethod);
    }

    [Fact]
    public void INV_X04_HighRiskFieldMustBeConfirmedWhateverTheConfidence()
    {
        var book = new Book();
        var entry = Entry();
        var record = Record(book, entry);
        entry.ApplyMatchCandidates([book.Party.Id]);

        F.Throws("X04.HighRiskFieldUnconfirmed", () => record.ApproveEntry(entry.Id, F.Accountant, F.Now));

        ConfirmHighRisk(record, entry, book.Party.Id);
        record.ApproveEntry(entry.Id, F.Accountant, F.Now);

        Assert.Equal(EntryResolution.Approved, entry.Resolution);
        Assert.All(entry.Fields.Values, f => Assert.Equal(f.EffectiveValue, f.ApprovedValue));
        Assert.Equal(RiskLevel.Medium, entry.Fields[FieldPaths.Date].RiskLevel);
        Assert.Equal(RiskLevel.Low, entry.Fields[FieldPaths.Description].RiskLevel);
    }

    [Fact]
    public void INV_X05_NoAutomaticPartyLinkWithSeveralCandidates()
    {
        var entry = Entry();
        entry.ApplyMatchCandidates([PartyId.New(), PartyId.New()]);
        Assert.Null(entry.MatchedPartyId);
        Assert.Equal(2, entry.MatchCandidates.Count);
        F.Throws("X05.PartyNotMatched", () => entry.ConfirmField(FieldPaths.Party, F.Accountant, F.Now));

        var only = PartyId.New();
        entry.ApplyMatchCandidates([only]);
        Assert.Equal(only, entry.MatchedPartyId);
        Assert.False(entry.Fields[FieldPaths.Party].IsConfirmed);   // still High risk: needs the accountant
    }

    [Fact]
    public void INV_X06_ObservationBecomesDraftOnlyByAccountant()
    {
        var book = new Book();
        var record = Record(book);
        var observation = Assert.Single(record.Observations);

        // Observation has no behaviour that can produce a transaction or an approved entry.
        Assert.DoesNotContain(typeof(Observation).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            m => m.ReturnType == typeof(AccountTransaction) || m.ReturnType == typeof(ExtractedEntry));

        var entry = record.CreateEntryFromObservation(observation.Id, F.Accountant);
        Assert.Equal(observation.Id, entry.CreatedFromObservationId);
        Assert.Equal(F.Accountant, entry.CreatedManuallyBy);
        Assert.Equal(EntryResolution.Pending, entry.Resolution);
        Assert.All(entry.Fields.Values.Where(f => f.RiskLevel == RiskLevel.High), f => Assert.False(f.IsConfirmed));
        Assert.Equal(1, record.UnresolvedEntryCount);
    }

    [Fact]
    public void INV_L07_ApprovedEntryIsPostedOnce_ReprocessingDoesNotDuplicate()
    {
        var book = new Book();
        var entry = Entry();
        var record = Record(book, entry);
        ConfirmHighRisk(record, entry, book.Party.Id);
        record.ApproveEntry(entry.Id, F.Accountant, F.Now);

        var proposal = entry.ToProposal();
        var tx = book.Draft(proposal.Type, proposal.Amount, proposal.Date, proposal.Direction, proposal.Description, proposal.SourceEntryId);
        book.PostExisting(tx);
        record.MarkEntryPosted(entry.Id, tx);

        Assert.Equal(tx.Id, entry.PostedTransactionId);
        F.Throws("L07.AlreadyPosted", () => record.MarkEntryPosted(entry.Id, tx));
        var unrelated = book.Draft(TransactionType.CreditSale, F.Usd(1));
        F.Throws("L07.SourceMismatch", () => record.MarkEntryPosted(entry.Id, unrelated));

        // Reprocessing would give the same paper line a new entry id, so it is refused once anything was approved.
        F.Throws("L07.ReprocessAfterApproval",
            () => ExtractionRecord.CreateNext(Doc, book.Merchant.Id, ProcessingRunId.New(), record, [Entry()], [], F.Now));
        Assert.True(record.IsCurrent);

        // A second transaction from the same entry is refused by the posting policy as well.
        var duplicate = book.Draft(proposal.Type, proposal.Amount, proposal.Date, proposal.Direction, proposal.Description, proposal.SourceEntryId);
        F.Throws("L07.DuplicateSource", () => book.PostExisting(duplicate));
        Assert.Equal(tx.Id, entry.PostedTransactionId);
    }

    [Fact]
    public void Unapproved_entry_cannot_be_marked_posted_and_resolutions_are_final()
    {
        var book = new Book();
        var a = Entry();
        var b = Entry();
        var record = Record(book, a, b);
        var tx = book.Draft(TransactionType.CreditSale, F.Usd(100), source: a.Id);
        F.Throws("L07.NotApproved", () => record.MarkEntryPosted(a.Id, tx));

        record.RejectEntry(a.Id, "مكرر", F.Accountant, F.Now);
        record.IgnoreEntry(b.Id);
        Assert.Equal(0, record.UnresolvedEntryCount);
        F.Throws("ENTRY.Resolved", () => record.IgnoreEntry(a.Id));
    }

    [Fact]
    public void Proposal_parses_values_and_rejects_garbage()
    {
        var entry = Entry();
        entry.ApplyMatchCandidates([PartyId.New()]);
        var proposal = entry.ToProposal();
        Assert.Equal(F.Usd(100), proposal.Amount);
        Assert.Equal(TransactionType.CreditSale, proposal.Type);
        Assert.Equal(BusinessDate.Of(2026, 12, 9), proposal.Date);
        Assert.Equal(Doc, proposal.SupportingDocument);

        F.Throws("ENTRY.InvalidValue", () => Entry("abc").ToProposal());
        F.Throws("ENTRY.InvalidValue", () => Entry(currency: "3").ToProposal());
        Assert.Equal(CurrencyCode.SYP_UNSPECIFIED, Entry(currency: "SYP_UNSPECIFIED").ToProposal().Amount.Currency);
    }

    [Fact]
    public void Extraction_versions_must_reference_the_same_document()
    {
        var book = new Book();
        var foreign = new ExtractedEntry("x", new PageReference(DocumentId.New(), 1), []);
        F.Throws("EXT.OtherDocument", () => ExtractionRecord.CreateNext(Doc, book.Merchant.Id, ProcessingRunId.New(), null, [foreign], [], F.Now));
    }
}

public class ValidatorTests
{
    [Fact]
    public void Written_balance_checker_warns_once_per_paper_mistake()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => ExtractedEntryId.New()).ToArray();
        var lines = new[]
        {
            new LedgerLineInput(ids[0], EntryDirection.Debit, F.Usd(100), 600m),   // 500 + 100 = 600 ✓
            new LedgerLineInput(ids[1], EntryDirection.Credit, F.Usd(50), 560m),   // expected 550 ✗
            new LedgerLineInput(ids[2], EntryDirection.Debit, F.Usd(40), 600m),    // 560 + 40 = 600 ✓ (resynced)
            new LedgerLineInput(ids[3], EntryDirection.Debit, F.Usd(1), null),
        };

        var issues = WrittenBalanceChecker.Check(new SignedBalance(500m, CurrencyCode.USD), lines);

        var issue = Assert.Single(issues);
        Assert.Equal(ids[1], issue.EntryId);
        Assert.Equal(10m, issue.Difference);
    }

    [Fact]
    public void Invoice_arithmetic_detects_line_and_total_errors()
    {
        var items = new[]
        {
            new ExtractedInvoiceItem("قماش", 3, "متر", 10m, 30m),
            new ExtractedInvoiceItem("خيط", 2, "بكرة", 5m, 12m),   // should be 10
        };
        var issues = InvoiceArithmeticValidator.Validate(items, 40m);
        Assert.Contains(issues, i => i is { Kind: InvoiceIssueKind.LineTotalMismatch, ItemIndex: 1, Expected: 10m });
        Assert.Contains(issues, i => i is { Kind: InvoiceIssueKind.InvoiceTotalMismatch, Expected: 42m, Written: 40m });
        Assert.Empty(InvoiceArithmeticValidator.Validate([items[0]], 30m));
    }
}
