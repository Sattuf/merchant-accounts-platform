using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Platform.Api.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Email = "admin@test.test";
    public const string Password = "a-long-test-password";

    public int LoginPerMinute { get; init; } = 100;

    // A web root with a stand-in index.html, so the tests do not depend on the SPA build.
    private static readonly string WebRoot = CreateWebRoot();

    private static string CreateWebRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "platform-api-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<!doctype html><html lang=\"ar\" dir=\"rtl\"><title>test</title></html>");
        return dir;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(WebRoot);
        builder.UseSetting("Store:Mode", "InMemory");
        builder.UseSetting("Extraction:Providers", "off");   // never call a real model from tests, whatever keys the machine has
        builder.UseSetting("Auth:CookieSecure", "SameAsRequest");
        builder.UseSetting("Auth:LoginPerMinute", LoginPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Admin:Email", Email);
        builder.UseSetting("Admin:Password", Password);
    }

    public HttpClient Anonymous(bool writeHeader = true)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });
        if (writeHeader) client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        return client;
    }

    public async Task<HttpClient> SignedInAsync()
    {
        var client = Anonymous();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = Email, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }
}

internal static class Http
{
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task<string> ProblemCodeAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        var json = await response.JsonAsync(expected);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        return json.GetProperty("code").GetString()!;
    }

    public static string S(this JsonElement e, string name) => e.GetProperty(name).GetString()!;
}
