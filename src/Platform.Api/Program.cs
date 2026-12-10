using Platform.Api;
using Platform.Api.Endpoints;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 25 * 1024 * 1024);
builder.AddPlatform();

var app = builder.Build();

app.UseDomainErrors();
app.Use(async (context, next) =>
{
    var h = context.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "same-origin";
    h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; object-src 'none'; frame-ancestors 'none'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseWriteHeaderCheck();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

var api = app.MapGroup("/api/v1");
api.MapAuth();
var secured = api.MapGroup("").RequireAuthorization();
secured.MapLedger();
secured.MapDocuments();
api.MapFallback(() => Results.Problem(statusCode: 404, title: "Unknown API route.", extensions: new Dictionary<string, object?> { ["code"] = "NOT_FOUND" }));

// Client-side routes of the SPA fall back to index.html.
app.MapFallbackToFile("index.html").AllowAnonymous();

await app.InitializeAsync();
await app.RunAsync();

public partial class Program;
