using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Platform.Api.Tests;

public sealed class SecurityTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Health_is_public()
    {
        var json = await (await factory.Anonymous().GetAsync("/health")).JsonAsync();
        Assert.Equal("ok", json.S("status"));
    }

    [Theory]
    [InlineData("/api/v1/merchants")]
    [InlineData("/api/v1/rates")]
    [InlineData("/api/v1/documents")]
    [InlineData("/api/v1/audit")]
    [InlineData("/api/v1/auth/me")]
    public async Task Api_requires_login(string path)
    {
        var response = await factory.Anonymous().GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Writes_without_the_script_header_are_refused()
    {
        var client = factory.Anonymous(writeHeader: false);
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = ApiFactory.Email, password = ApiFactory.Password });
        Assert.Equal("HTTP.MissingWriteHeader", await response.ProblemCodeAsync(HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Wrong_password_gives_a_uniform_error()
    {
        var client = factory.Anonymous();
        var wrongPassword = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = ApiFactory.Email, password = "not-the-password" });
        var unknownUser = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@test.test", password = "not-the-password" });
        Assert.Equal("AUTH.InvalidCredentials", await wrongPassword.ProblemCodeAsync(HttpStatusCode.Unauthorized));
        Assert.Equal("AUTH.InvalidCredentials", await unknownUser.ProblemCodeAsync(HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task Login_sets_a_strict_http_only_cookie_and_logout_clears_it()
    {
        var client = factory.Anonymous();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = ApiFactory.Email, password = ApiFactory.Password });
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ApiFactory.Email, (await (await client.GetAsync("/api/v1/auth/me")).JsonAsync()).S("email"));

        await (await client.PostAsync("/api/v1/auth/logout", null)).JsonAsync(HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Security_headers_are_sent()
    {
        var response = await factory.Anonymous().GetAsync("/health");
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("default-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Unknown_api_route_is_404_problem_and_spa_routes_fall_back_to_index()
    {
        var client = await factory.SignedInAsync();
        Assert.Equal("NOT_FOUND", await (await client.GetAsync("/api/v1/nope")).ProblemCodeAsync(HttpStatusCode.NotFound));
        var spa = await factory.Anonymous().GetAsync("/merchants/123");
        Assert.Equal(HttpStatusCode.OK, spa.StatusCode);
        Assert.Equal("text/html", spa.Content.Headers.ContentType?.MediaType);
    }
}

public sealed class LoginRateLimitTests
{
    [Fact]
    public async Task Too_many_login_attempts_are_throttled()
    {
        await using var factory = new ApiFactory { LoginPerMinute = 3 };
        var client = factory.Anonymous();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            codes.Add((await client.PostAsJsonAsync("/api/v1/auth/login", new { email = "x@test.test", password = "wrong-password!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, codes[0]);
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
    }
}

public sealed class JourneyTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static byte[] Png()
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 3, 32, 0, 0, 4, 176 };
        bytes.AddRange([8, 2, 0, 0, 0, 0, 0, 0, 0, (byte)Random.Shared.Next(256), (byte)Random.Shared.Next(256)]);
        return [.. bytes];
    }

    [Fact]
    public async Task Merchant_to_statement_over_http()
    {
        var c = await factory.SignedInAsync();

        await (await c.PostAsJsonAsync("/api/v1/rates", new { @base = "USD", quote = "TRY", buy = "34.00", sell = "34.20" })).JsonAsync();
        var merchant = await (await c.PostAsJsonAsync("/api/v1/merchants", new { name = "محل الأمانة" })).JsonAsync();
        var m = merchant.S("id");
        var party = await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/parties",
            new { displayName = "أحمد", isCustomer = true, isSupplier = false, ratePolicy = "ByDirection", aliases = new[] { "ابو محمد" } })).JsonAsync();
        var p = party.S("id");

        // Posting with an idempotency key twice returns the same row.
        var sale = new { partyId = p, type = "CreditSale", amount = "1000", currency = "USD", date = "2026-12-01", postNow = true };
        var req1 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/merchants/{m}/transactions") { Content = JsonContent.Create(sale) };
        req1.Headers.Add("Idempotency-Key", "sale-1");
        var req2 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/merchants/{m}/transactions") { Content = JsonContent.Create(sale) };
        req2.Headers.Add("Idempotency-Key", "sale-1");
        var t1 = await (await c.SendAsync(req1)).JsonAsync();
        var t2 = await (await c.SendAsync(req2)).JsonAsync();
        Assert.Equal(t1.S("id"), t2.S("id"));
        Assert.Equal("1000.00", t1.S("amount"));   // amounts are exact strings

        var payment = await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/transactions",
            new { partyId = p, type = "PaymentReceived", amount = "3420", currency = "TRY", date = "2026-12-02", postNow = true })).JsonAsync();

        var conversion = new { partyId = p, targetCurrency = "USD", relatedPaymentId = payment.S("id") };
        var preview = await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/conversions/preview", conversion)).JsonAsync();
        Assert.Equal("100.00", preview.S("targetAmount"));
        await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/conversions", conversion)).JsonAsync();
        Assert.Equal("CONV.PaymentAlreadySettled",
            await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/conversions", conversion)).ProblemCodeAsync(HttpStatusCode.Conflict));

        var parties = await (await c.GetAsync($"/api/v1/merchants/{m}/parties?search=ابو")).JsonAsync();
        var balances = parties[0].GetProperty("balances").EnumerateArray().ToDictionary(b => b.S("currency"), b => b.S("balance"));
        Assert.Equal("900.00", balances["USD"]);
        Assert.False(balances.ContainsKey("TRY"));

        // Reversal instead of edit.
        Assert.StartsWith("L03", await (await c.PutAsJsonAsync($"/api/v1/merchants/{m}/transactions/{t1.S("id")}",
            new { amount = "1", currency = "USD", date = "2026-12-01" })).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));

        // Document: upload → manual extraction → review → approve → ledger.
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "page.png");
        form.Add(new StringContent(m), "merchantId");
        var doc = await (await c.PostAsync("/api/v1/documents", form)).JsonAsync(HttpStatusCode.Created);
        var d = doc.S("id");
        Assert.Equal("image/png", (await c.GetAsync($"/api/v1/documents/{d}/file")).Content.Headers.ContentType?.MediaType);

        var detail = await (await c.PostAsJsonAsync($"/api/v1/documents/{d}/manual-extraction", new
        {
            entries = new[] { new { partyId = p, type = "CreditSale", amount = "50", currency = "USD", date = "2026-12-05", pageNumber = 1 } },
        })).JsonAsync();
        var e = detail.GetProperty("extraction").GetProperty("entries")[0].S("id");
        await (await c.PostAsync($"/api/v1/documents/{d}/entries/{e}/confirm-all", null)).JsonAsync();
        var approved = await (await c.PostAsync($"/api/v1/documents/{d}/entries/{e}/approve", null)).JsonAsync();
        Assert.Equal("Approved", approved.GetProperty("extraction").GetProperty("entries")[0].S("resolution"));
        await (await c.PostAsync($"/api/v1/documents/{d}/approve", null)).JsonAsync();

        // Statement and Excel.
        var st = await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/parties/{p}/statements", new { from = "2026-12-01", to = "2026-12-31" })).JsonAsync();
        var s = st.GetProperty("summary").S("id");
        var xlsx = await c.GetAsync($"/api/v1/merchants/{m}/statements/{s}/xlsx");
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsx.Content.Headers.ContentType?.MediaType);

        var audit = await (await c.GetAsync($"/api/v1/audit?merchantId={m}")).JsonAsync();
        Assert.Contains(audit.EnumerateArray(), a => a.S("eventType") == "ExtractedEntryApproved");
    }

    [Fact]
    public async Task Errors_map_to_problem_codes()
    {
        var c = await factory.SignedInAsync();
        var missing = Guid.NewGuid();
        Assert.Equal("NOT_FOUND", await (await c.GetAsync($"/api/v1/merchants/{missing}")).ProblemCodeAsync(HttpStatusCode.NotFound));

        var m = (await (await c.PostAsJsonAsync("/api/v1/merchants", new { name = "تاجر" })).JsonAsync()).S("id");
        var p = (await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/parties", new { displayName = "سامر", isCustomer = true, isSupplier = false })).JsonAsync()).S("id");
        Assert.Equal("INPUT.Invalid", await (await c.PostAsJsonAsync($"/api/v1/merchants/{m}/transactions",
            new { partyId = p, type = "CreditSale", amount = "1e3", currency = "USD", date = "2026-12-01", postNow = true })).ProblemCodeAsync(HttpStatusCode.UnprocessableEntity));

        var key = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/merchants/{m}/transactions")
        { Content = JsonContent.Create(new { partyId = p, type = "CreditSale", amount = "5", currency = "USD", date = "2026-12-01", postNow = true }) };
        key.Headers.Add("Idempotency-Key", "dup");
        await (await c.SendAsync(key)).JsonAsync();
        var different = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/merchants/{m}/transactions")
        { Content = JsonContent.Create(new { partyId = p, type = "CreditSale", amount = "6", currency = "USD", date = "2026-12-01", postNow = true }) };
        different.Headers.Add("Idempotency-Key", "dup");
        Assert.StartsWith("L08", await (await c.SendAsync(different)).ProblemCodeAsync(HttpStatusCode.Conflict));

        using var form = new MultipartFormDataContent { { new ByteArrayContent("not an image"u8.ToArray()), "file", "x.png" } };
        var bad = await c.PostAsync("/api/v1/documents", form);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
    }
}

public sealed class AiExtractionApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Without_api_keys_ai_is_reported_off_and_requests_get_a_clear_code()
    {
        var http = await factory.SignedInAsync();
        var status = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/ai/status");
        Assert.False(status.GetProperty("enabled").GetBoolean());
        var response = await http.PostAsync($"/api/v1/documents/{Guid.CreateVersion7()}/ai-extraction", null);
        Assert.Equal(422, (int)response.StatusCode);
        Assert.Contains("EXT.AiDisabled", await response.Content.ReadAsStringAsync());
    }
}

public sealed class AiConfigurationTests
{
    private static Platform.Application.AiExtractionOptions Build(params (string Key, string? Value)[] settings) =>
        Platform.Api.ApiSetup.BuildAiOptions(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());

    [Fact]
    public void Providers_follow_the_configured_order_and_need_a_key()
    {
        Assert.Equal(["claude", "gemini"], Build(("Anthropic:ApiKey", "k1"), ("Gemini:ApiKey", "k2")).Readers.Select(r => r.Provider));
        Assert.Equal(["gemini", "claude"], Build(("Extraction:Providers", "gemini, claude"), ("ANTHROPIC_API_KEY", "k1"), ("GEMINI_API_KEY", "k2")).Readers.Select(r => r.Provider));
        Assert.Equal(["gemini"], Build(("Gemini:ApiKey", "k2")).Readers.Select(r => r.Provider));   // no Claude key: Gemini alone
        Assert.False(Build().Enabled);
        Assert.False(Build(("Extraction:Providers", "off"), ("Anthropic:ApiKey", "k1")).Enabled);
        Assert.Equal("claude-opus-5-5", Build(("Anthropic:ApiKey", "k1")).Readers[0].Model);
        Assert.Equal("gemini-x", Build(("Gemini:ApiKey", "k"), ("Gemini:Model", "gemini-x")).Readers[0].Model);
        Assert.False(Build(("Gemini:ApiKey", "k"), ("Extraction:AutoOnUpload", "false")).AutoOnUpload);
        Assert.Throws<InvalidOperationException>(() => Build(("Extraction:Providers", "gpt")));
        Assert.Equal(["demo"], Build(("Extraction:AllowDemo", "true")).Readers.Select(r => r.Provider));                        // dev, no keys
        Assert.Equal(["claude"], Build(("Extraction:AllowDemo", "true"), ("Anthropic:ApiKey", "k")).Readers.Select(r => r.Provider)); // never mixed
        Assert.False(Build(("Extraction:AllowDemo", "true"), ("Extraction:Providers", "off")).Enabled);
    }
}
