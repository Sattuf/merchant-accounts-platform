using Platform.Domain.SharedKernel;

namespace Platform.Application.Tests;

public sealed class DocumentsAndStatementsTests
{
    internal static byte[] Png(int width = 800, int height = 1200, byte salt = 0)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        bytes.AddRange(BitConverter.GetBytes(width).Reverse());
        bytes.AddRange(BitConverter.GetBytes(height).Reverse());
        bytes.AddRange([8, 2, 0, 0, 0, 0, 0, 0, 0, salt]);
        return [.. bytes];
    }

    private static async Task<DocumentSummaryView> UploadAsync(TestApp app, MerchantId? m, byte[]? content = null) =>
        await app.Documents.UploadAsync(new MemoryStream(content ?? Png()), "page.png", m?.Value, "Upload", app.Admin);

    [Fact]
    public async Task Upload_rejects_files_that_are_not_images_or_pdf()
    {
        var app = new TestApp();
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Documents.UploadAsync(new MemoryStream("hello"u8.ToArray()), "x.png", null, "Upload", app.Admin)));
    }

    [Fact]
    public async Task Same_file_twice_is_flagged_as_duplicate()
    {
        var app = new TestApp();
        var (m, _) = await app.MerchantWithPartyAsync();
        var first = await UploadAsync(app, m);
        var second = await UploadAsync(app, m);
        Assert.False(first.DuplicateSuspected);
        Assert.True(second.DuplicateSuspected);
        Assert.Equal(first.Id, second.DuplicateOf);
    }

    [Fact]
    public async Task Unassigned_document_can_be_assigned_later()
    {
        var app = new TestApp();
        var (m, _) = await app.MerchantWithPartyAsync();
        var doc = await UploadAsync(app, null);
        Assert.Equal("Unassigned", doc.Status);
        var assigned = await app.Documents.AssignAsync(new(doc.Id), new AssignRequest(m.Value), app.Admin);
        Assert.Equal("Assigned", assigned.Document.Status);
        await using var file = (await app.Documents.OpenFileAsync(new(doc.Id))).Content;
        Assert.Equal(Png().Length, file.Length);
    }

    [Fact]
    public async Task Manual_extraction_review_and_approval_posts_to_the_ledger_once()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var doc = await UploadAsync(app, m);
        var id = new DocumentId(doc.Id);

        var detail = await app.Documents.ManualExtractionAsync(id, new ManualExtractionRequest(
            [new ManualEntryInput("ابو محمد", null, "CreditSale", null, "250", "USD", "2026-12-05", "قماش", 1, 1, null)],
            [new ManualObservationInput("ملاحظة على الهامش", null, null, null, 1)], "LedgerPage", "2026-12-05"), app.Admin);

        Assert.Equal("AwaitingReview", detail.Document.Status);
        var entry = detail.Extraction!.Entries.Single();
        Assert.Contains(p.Value, entry.MatchCandidates.Append(entry.MatchedPartyId ?? Guid.Empty));

        // Approval without review is refused (X03: high-risk fields must be confirmed by a person).
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Documents.ApproveEntryAsync(id, new(entry.Id), app.Admin)));

        if (entry.MatchedPartyId is null) await app.Documents.ChoosePartyAsync(id, new(entry.Id), new PartyChoice(p.Value), app.Admin);
        await app.Documents.CorrectFieldAsync(id, new(entry.Id), "amount", new FieldCorrection("260"), app.Admin);
        await app.Documents.ConfirmAllAsync(id, new(entry.Id), app.Admin);
        var approved = await app.Documents.ApproveEntryAsync(id, new(entry.Id), app.Admin);

        var posted = approved.Extraction!.Entries.Single();
        Assert.Equal("Approved", posted.Resolution);
        Assert.NotNull(posted.PostedTransactionId);
        var amount = posted.Fields.Single(f => f.Path == "amount");
        Assert.Equal("250", amount.ExtractedValue);   // the model/typist value is kept
        Assert.Equal("260", amount.ApprovedValue);

        var party = await app.Ledger.GetPartyAsync(m, p);
        var tx = party.Transactions.Single();
        Assert.Equal("260.00", tx.Amount);
        Assert.Equal("Extraction", tx.Origin);
        Assert.Contains(doc.Id, tx.SupportingDocuments);

        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Documents.ApproveEntryAsync(id, new(entry.Id), app.Admin)));
        Assert.Single((await app.Ledger.GetPartyAsync(m, p)).Transactions);

        var done = await app.Documents.ApproveAsync(id, app.Admin);
        Assert.Equal("Approved", done.Document.Status);
    }

    [Fact]
    public async Task Rejected_entries_never_reach_the_ledger()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var doc = await UploadAsync(app, m);
        var id = new DocumentId(doc.Id);
        var detail = await app.Documents.ManualExtractionAsync(id, new ManualExtractionRequest(
            [new ManualEntryInput(null, p.Value, "CreditSale", null, "10", "USD", "2026-12-05", null, 1, null, null)], null, null, null), app.Admin);
        var entry = detail.Extraction!.Entries.Single();
        var rejected = await app.Documents.RejectEntryAsync(id, new(entry.Id), new ReasonRequest("مكرر"), app.Admin);
        Assert.Equal("Rejected", rejected.Extraction!.Entries.Single().Resolution);
        Assert.Empty((await app.Ledger.GetPartyAsync(m, p)).Transactions);
    }

    [Fact]
    public async Task Statement_is_a_frozen_snapshot_and_becomes_stale()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.QuotesAsync();
        await app.PostAsync(m, p, "CreditSale", "100", "USD", date: "2026-12-01");
        await app.PostAsync(m, p, "CreditSale", "3420", "TRY", date: "2026-12-02");

        var st = await app.Statements.GenerateAsync(m, p, new GenerateStatementRequest("2026-12-01", "2026-12-31", "Consolidated", "USD"), app.Admin);
        Assert.Equal(2, st.Sections.Count);
        Assert.NotNull(st.Consolidated);
        Assert.Equal("200.29", st.Consolidated!.Total);   // 100 USD + 3420 TRY at mid 34.10 (informative only)
        Assert.False(st.IsStale);

        await app.PostAsync(m, p, "PaymentReceived", "10", "USD", date: "2026-12-03");
        var again = await app.Statements.GetAsync(m, new(st.Summary.Id));
        Assert.True(again.IsStale);
        Assert.Equal(st.Sections.Single(s => s.Currency == "USD").ClosingBalance, again.Sections.Single(s => s.Currency == "USD").ClosingBalance);

        var file = await app.Statements.ExportExcelAsync(m, new(st.Summary.Id), app.Admin);
        Assert.True(file.Content.Length > 1000);
        Assert.Equal((byte)'P', file.Content[0]);   // xlsx is a zip

        var delivered = await app.Statements.MarkDeliveredAsync(m, new(st.Summary.Id), app.Admin);
        Assert.Equal("Delivered", delivered.Summary.Status);
        var again2 = await app.Statements.ExportExcelAsync(m, new(st.Summary.Id), app.Admin);   // re-export never rewrites the file
        Assert.Equal(file.Content, again2.Content);
    }

    [Fact]
    public async Task Statement_is_delivered_only_after_export()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "CreditSale", "100", "USD", date: "2026-12-01");
        var st = await app.Statements.GenerateAsync(m, p, new GenerateStatementRequest("2026-12-01", "2026-12-31", null, null), app.Admin);
        Assert.Equal("STMT.InvalidTransition", await TestApp.FailsAsync(() => app.Statements.MarkDeliveredAsync(m, new(st.Summary.Id), app.Admin)));
        await app.Statements.ExportExcelAsync(m, new(st.Summary.Id), app.Admin);
        Assert.Equal("Delivered", (await app.Statements.MarkDeliveredAsync(m, new(st.Summary.Id), app.Admin)).Summary.Status);
    }

    [Fact]
    public async Task Admin_login_with_password_and_totp()
    {
        var app = new TestApp();
        Assert.True(await app.Auth.EnsureAdminAsync("Admin@Example.test", "correct horse battery", "المدير"));
        Assert.False(await app.Auth.EnsureAdminAsync("admin@example.test", "correct horse battery", "المدير"));

        Assert.Equal("AUTH.InvalidCredentials", await TestApp.FailsAsync(() => app.Auth.LoginAsync("admin@example.test", "wrong password!!", null)));
        var user = await app.Auth.LoginAsync("ADMIN@example.test", "correct horse battery", null);

        var setup = await app.Auth.BeginTotpSetupAsync(new(user.Id));
        var code = Totp.Compute(setup.Secret, app.Clock.Now.ToUnixTimeSeconds() / 30);
        await app.Auth.EnableTotpAsync(new(user.Id), code);

        Assert.Equal("AUTH.TotpRequired", await TestApp.FailsAsync(() => app.Auth.LoginAsync("admin@example.test", "correct horse battery", null)));
        Assert.Equal("AUTH.InvalidCredentials", await TestApp.FailsAsync(() => app.Auth.LoginAsync("admin@example.test", "correct horse battery", "123456")));
        var ok = await app.Auth.LoginAsync("admin@example.test", "correct horse battery", Totp.Compute(setup.Secret, app.Clock.Now.ToUnixTimeSeconds() / 30));
        Assert.True(ok.TotpEnabled);
    }
}
