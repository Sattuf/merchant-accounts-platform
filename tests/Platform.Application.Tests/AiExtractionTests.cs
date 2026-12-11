using Platform.Application;
using Platform.Domain.SharedKernel;
using Platform.Infrastructure.Extraction;

namespace Platform.Application.Tests;

public sealed class AiExtractionTests
{
    private static readonly Dictionary<string, decimal> Sure = new() { ["party"] = 0.97m, ["amount"] = 0.98m, ["currency"] = 0.9m, ["type"] = 0.9m, ["date"] = 0.95m };

    private static PageReading Page(params ReadEntry[] entries) =>
        new("LedgerPage", "2026-12-08", entries, [new ReadObservation("المجموع ٣٠٠", "مجموع الصفحة", "300", "USD", 1)]);

    private static ReadEntry Line(string? party, string? amount, string? currency = "USD", string? type = "CreditSale", int line = 1) =>
        new(1, line, party, type, "", amount, currency, "2026-12-08", "قماش", "", Sure);

    private static async Task<(TestApp App, MerchantId M, DocumentId Doc)> UploadedAsync(params IDocumentReader[] readers)
    {
        var app = new TestApp();
        app.Readers.AddRange(readers);
        var (m, _) = await app.MerchantWithPartyAsync();
        var doc = await app.Documents.UploadAsync(new MemoryStream(DocumentsAndStatementsTests.Png()), "page.png", m.Value, "Upload", app.Admin);
        return (app, m, new DocumentId(doc.Id));
    }

    [Fact]
    public async Task Upload_starts_reading_and_the_result_is_a_reviewable_draft()
    {
        var claude = new FakeReader("claude", _ => Page(Line("ابو محمد", "٢٥٠"), Line("زبون جديد", "1,200.50", "TRY", "PaymentReceived", 2)));
        var (app, m, id) = await UploadedAsync(claude);
        Assert.Equal([id], app.Queue.Items);
        Assert.Equal("Processing", (await app.Documents.GetAsync(id)).Document.Status);

        await app.AiExtraction.ProcessAsync(id);

        var detail = await app.Documents.GetAsync(id);
        Assert.Equal("AwaitingReview", detail.Document.Status);
        Assert.Equal("LedgerPage", detail.Document.Category);
        Assert.Equal("2026-12-08", detail.Document.DocumentDate);
        var request = Assert.Single(claude.Requests);
        Assert.Equal("محل الأمانة", request.MerchantName);
        Assert.Contains("أحمد", request.KnownPartyNames);

        var entries = detail.Extraction!.Entries;
        Assert.Equal(2, entries.Count);
        var first = entries[0];
        Assert.NotNull(first.MatchedPartyId);                                   // alias "ابو محمد" → أحمد (X05)
        var amount = first.Fields.Single(f => f.Path == "amount");
        Assert.Equal("250", amount.ExtractedValue);                             // Arabic-Indic digits normalized
        Assert.Equal(0.98m, amount.Confidence);
        Assert.False(amount.IsConfirmed);                                       // high-risk fields always need the accountant
        Assert.Equal("Debit", first.Fields.Single(f => f.Path == "direction").ExtractedValue);   // from the type
        Assert.Equal("1200.50", entries[1].Fields.Single(f => f.Path == "amount").ExtractedValue);
        Assert.Equal("Credit", entries[1].Fields.Single(f => f.Path == "direction").ExtractedValue);
        Assert.Single(detail.Extraction.Observations);

        var run = Assert.Single(detail.Runs);
        Assert.Equal(("ai-1", "claude", "claude-test", true), (run.PipelineVersion, run.Provider, run.Model, run.Succeeded));
    }

    [Fact]
    public async Task A_suspected_duplicate_is_not_read_automatically()
    {
        var claude = new FakeReader("claude", _ => Page(Line("ابو محمد", "250")));
        var (app, m, first) = await UploadedAsync(claude);
        var copy = await app.Documents.UploadAsync(new MemoryStream(DocumentsAndStatementsTests.Png()), "again.png", m.Value, "Upload", app.Admin);
        Assert.True(copy.DuplicateSuspected);
        Assert.Equal("Assigned", copy.Status);
        Assert.Equal([first], app.Queue.Items);
    }

    [Fact]
    public async Task The_issuer_name_on_the_paper_is_kept_as_a_tagged_note()
    {
        var gemini = new FakeReader("gemini", _ => Page(Line("ابو محمد", "250")) with { IssuerName = "  محلات النور  " });
        var (app, _, id) = await UploadedAsync(gemini);

        await app.AiExtraction.ProcessAsync(id);

        var issuer = Assert.Single((await app.Documents.GetAsync(id)).Extraction!.Observations, o => o.ProbableMeaning == AiExtractionService.IssuerMeaning);
        Assert.Equal("محلات النور", issuer.Text);
    }

    [Fact]
    public async Task A_provider_that_never_answers_is_cut_off_and_the_next_one_reads()
    {
        var gemini = new FakeReader("gemini", _ => Page(Line("ابو محمد", "250")));
        var (app, _, id) = await UploadedAsync(new SilentReader(), gemini);
        var service = new AiExtractionService(app.Store, app.Files, app.Clock, app.Ai with { ReaderTimeout = TimeSpan.FromMilliseconds(200) });

        await service.ProcessAsync(id);

        var run = Assert.Single((await app.Documents.GetAsync(id)).Runs);
        Assert.Equal([("read:claude", false), ("read:gemini", true), ("map", true)], run.Stages.Select(s => (s.Stage, s.Succeeded)).ToList());
        Assert.Contains("No answer", run.Stages[0].Error);
    }

    private sealed class SilentReader : IDocumentReader
    {
        public string Provider => "claude";
        public string Model => "hangs";
        public async Task<PageReading> ReadAsync(ReadingRequest request, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Gemini_is_used_when_Claude_fails_and_both_attempts_are_recorded()
    {
        var claude = new FakeReader("claude", _ => throw new ReaderException("Claude declined to read this document."));
        var gemini = new FakeReader("gemini", _ => Page(Line("ابو محمد", "250")));
        var (app, _, id) = await UploadedAsync(claude, gemini);

        await app.AiExtraction.ProcessAsync(id);

        var detail = await app.Documents.GetAsync(id);
        Assert.Equal("AwaitingReview", detail.Document.Status);
        var run = Assert.Single(detail.Runs);
        Assert.Equal("gemini", run.Provider);
        Assert.Equal([("read:claude", false), ("read:gemini", true), ("map", true)], run.Stages.Select(s => (s.Stage, s.Succeeded)).ToList());
        Assert.Contains("declined", run.Stages[0].Error);
    }

    [Fact]
    public async Task When_every_provider_fails_the_document_is_failed_and_can_be_read_again()
    {
        var calls = 0;
        var claude = new FakeReader("claude", _ => ++calls == 1 ? throw new HttpRequestException("timeout") : Page(Line("ابو محمد", "10")));
        var (app, _, id) = await UploadedAsync(claude);

        await app.AiExtraction.ProcessAsync(id);
        var failed = await app.Documents.GetAsync(id);
        Assert.Equal("Failed", failed.Document.Status);
        Assert.Null(failed.Extraction);
        Assert.False(Assert.Single(failed.Runs).Succeeded);

        await app.AiExtraction.RequestAsync(id, app.Admin);
        await app.AiExtraction.ProcessAsync(id);
        Assert.Equal("AwaitingReview", (await app.Documents.GetAsync(id)).Document.Status);
    }

    [Fact]
    public async Task Unreadable_values_stay_visible_for_correction_and_empty_lines_become_notes()
    {
        var claude = new FakeReader("claude", _ => Page(Line("ابو محمد", "مئتان", "دينار"), Line(null, null, line: 2)));
        var (app, _, id) = await UploadedAsync(claude);

        await app.AiExtraction.ProcessAsync(id);

        var extraction = (await app.Documents.GetAsync(id)).Extraction!;
        var entry = Assert.Single(extraction.Entries);
        Assert.Equal("مئتان", entry.Fields.Single(f => f.Path == "amount").ExtractedValue);
        Assert.Equal("دينار", entry.Fields.Single(f => f.Path == "currency").ExtractedValue);
        Assert.Equal(2, extraction.Observations.Count);
    }

    [Fact]
    public async Task Ai_off_means_manual_upload_flow_and_a_clear_error()
    {
        var (app, _, id) = await UploadedAsync();
        Assert.Empty(app.Queue.Items);
        Assert.Equal("Assigned", (await app.Documents.GetAsync(id)).Document.Status);
        Assert.Equal("EXT.AiDisabled", await TestApp.FailsAsync(() => app.AiExtraction.RequestAsync(id, app.Admin)));
        Assert.False(app.AiExtraction.Status().Enabled);
    }

    [Fact]
    public async Task Manual_trigger_when_auto_reading_is_off_and_on_assignment()
    {
        var app = new TestApp { AutoRead = false };
        app.Readers.Add(new FakeReader("gemini", _ => Page(Line("ابو محمد", "5"))));
        var (m, _) = await app.MerchantWithPartyAsync();
        var doc = await app.Documents.UploadAsync(new MemoryStream(DocumentsAndStatementsTests.Png()), "p.png", null, "Upload", app.Admin);
        var id = new DocumentId(doc.Id);
        Assert.Equal("X02.NoMerchant", await TestApp.FailsAsync(() => app.AiExtraction.RequestAsync(id, app.Admin)));
        await app.Documents.AssignAsync(id, new AssignRequest(m.Value), app.Admin);
        Assert.Empty(app.Queue.Items);
        Assert.Equal("Processing", (await app.AiExtraction.RequestAsync(id, app.Admin)).Status);
        await app.AiExtraction.ProcessAsync(id);
        Assert.Equal("AwaitingReview", (await app.Documents.GetAsync(id)).Document.Status);
        Assert.Empty(await app.AiExtraction.PendingAsync());   // nothing is left in Processing after a successful read
    }

    [Fact]
    public async Task A_document_with_approved_lines_is_not_read_again()
    {
        var claude = new FakeReader("claude", _ => Page(Line("ابو محمد", "250")));
        var (app, _, id) = await UploadedAsync(claude);
        await app.AiExtraction.ProcessAsync(id);
        var entry = (await app.Documents.GetAsync(id)).Extraction!.Entries[0];
        await app.Documents.StartReviewAsync(id, app.Admin);
        await app.Documents.ConfirmAllAsync(id, new(entry.Id), app.Admin);
        await app.Documents.ApproveEntryAsync(id, new(entry.Id), app.Admin);

        Assert.Equal("L07.ReprocessAfterApproval", await TestApp.FailsAsync(() => app.AiExtraction.RequestAsync(id, app.Admin)));
        Assert.Single(claude.Requests);
    }

    [Theory]
    [InlineData("١٬٢٥٠٫٥", "1250.5")]
    [InlineData("1,250", "1250")]
    [InlineData("۳۰۰", "300")]
    [InlineData("-5", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    public void Amounts_are_read_tolerantly(string raw, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ReadingMapper.Amount(raw));

    [Theory]
    [InlineData("USD", CurrencyCode.USD)]
    [InlineData("دولار", CurrencyCode.USD)]
    [InlineData("تركي", CurrencyCode.TRY)]
    [InlineData("ليرة قديمة", CurrencyCode.SYP_OLD)]
    [InlineData("ل.س", CurrencyCode.SYP_UNSPECIFIED)]
    [InlineData("syp_old", CurrencyCode.SYP_OLD)]
    [InlineData("دينار", null)]
    public void Currencies_are_read_tolerantly(string raw, CurrencyCode? expected) => Assert.Equal(expected, ReadingMapper.Currency(raw));

    [Fact]
    public void System_only_types_and_bad_dates_are_not_accepted_from_a_model()
    {
        Assert.Null(ReadingMapper.Type("Reversal"));
        Assert.Null(ReadingMapper.Type("ConversionLeg"));
        Assert.Equal(Platform.Domain.Ledger.TransactionType.OpeningBalance, ReadingMapper.Type("OpeningBalance"));
        Assert.Null(ReadingMapper.Date("2026-13-01"));
        Assert.Null(ReadingMapper.Date("1990-01-01"));
        Assert.Equal("2026-12-08", Formats.Date(ReadingMapper.Date("٢٠٢٦-١٢-٠٨")!.Value));
    }

    [Fact]
    public void Provider_answers_are_parsed_including_a_code_fence_and_numbers_as_strings()
    {
        var reading = LedgerReading.Parse("""
            ```json
            {"category":"LedgerPage","issuerName":" شركة الأمل ","documentDate":"","entries":[{"pageNumber":0,"lineNumber":3,"partyName":"ابو محمد","type":"CreditSale",
             "direction":"","amount":"250","currency":"USD","date":"2026-12-08","description":"","writtenBalance":"900",
             "confidence":{"party":0.9,"type":"0.8","direction":0.5,"amount":1.4,"currency":0.9,"date":0.7}}],
             "observations":[{"text":"مشطوب","probableMeaning":"سطر مشطوب","amount":"","currency":"","pageNumber":1}]}
            ```
            """);
        var e = Assert.Single(reading.Entries);
        Assert.Equal((1, 3, "250", "900"), (e.PageNumber, e.LineNumber, e.Amount, e.WrittenBalance));
        Assert.Equal(1m, e.Confidence["amount"]);    // clamped
        Assert.Equal(0.8m, e.Confidence["type"]);
        Assert.Single(reading.Observations);
        Assert.Equal("شركة الأمل", reading.IssuerName);
        Assert.Null(LedgerReading.Parse("""{"category":"Other","issuerName":"","documentDate":"","entries":[],"observations":[]}""").IssuerName);
        Assert.Throws<System.Text.Json.JsonException>(() => LedgerReading.Parse("I cannot read this page."));
    }

    [Fact]
    public void Schema_and_prompt_are_consistent_with_the_domain()
    {
        using var schema = System.Text.Json.JsonDocument.Parse(LedgerReading.Schema);
        var item = schema.RootElement.GetProperty("properties").GetProperty("entries").GetProperty("items").GetProperty("properties");
        foreach (var type in item.GetProperty("type").GetProperty("enum").EnumerateArray().Select(v => v.GetString()).Where(v => v != ""))
        {
            Assert.NotNull(ReadingMapper.Type(type));
            Assert.Contains(type!, LedgerReading.SystemPrompt);
        }
        foreach (var currency in item.GetProperty("currency").GetProperty("enum").EnumerateArray().Select(v => v.GetString()).Where(v => v != ""))
        {
            Assert.NotNull(ReadingMapper.Currency(currency));
        }
        var prompt = LedgerReading.UserPrompt(new ReadingRequest([], "image/png", "محل", "2026-12-10", ["<script>", "أحمد"]));
        Assert.DoesNotContain("<script>", prompt);
        Assert.Contains("<known_parties>", prompt);
    }
}
