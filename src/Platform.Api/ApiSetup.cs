using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Platform.Application;
using Platform.Domain.SharedKernel;
using Platform.Infrastructure.Extraction;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Services;

namespace Platform.Api;

internal static class ApiSetup
{
    public const string LoginLimiter = "login";

    /// <summary>
    /// Readers in the order of Extraction:Providers (default "claude,gemini": Claude first, Gemini as fallback).
    /// A provider without an API key is skipped; with none, AI extraction is off and manual entry stays available.
    /// Keys: Anthropic:ApiKey or ANTHROPIC_API_KEY, Gemini:ApiKey or GEMINI_API_KEY — from the environment or .env, never from git.
    /// </summary>
    internal static AiExtractionOptions BuildAiOptions(IConfiguration config)
    {
        var readers = new List<IDocumentReader>();
        foreach (var name in (config["Extraction:Providers"] ?? "claude,gemini").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (name.ToLowerInvariant())
            {
                case "claude":
                    var anthropicKey = Key(config, "Anthropic:ApiKey", "ANTHROPIC_API_KEY");
                    if (anthropicKey is not null)
                    {
                        readers.Add(new ClaudeDocumentReader(new Anthropic.AnthropicClient { ApiKey = anthropicKey },
                            config["Anthropic:Model"] is { Length: > 0 } cm ? cm : ClaudeDocumentReader.DefaultModel));
                    }
                    break;
                case "gemini":
                    var geminiKey = Key(config, "Gemini:ApiKey", "GEMINI_API_KEY");
                    if (geminiKey is not null)
                    {
                        readers.Add(new GeminiDocumentReader(new Google.GenAI.Client(apiKey: geminiKey),
                            config["Gemini:Model"] is { Length: > 0 } gm ? gm : GeminiDocumentReader.DefaultModel,
                            config["Gemini:FallbackModels"] is { } fm ? fm.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null));
                    }
                    break;
                case "off" or "none":
                    return AiExtractionOptions.Disabled;
                default:
                    throw new InvalidOperationException($"Unknown extraction provider '{name}'. Use claude and/or gemini, or off.");
            }
        }
        // Development without any key: a sample reader, so the review flow can be tried. Never mixed with real providers.
        if (readers.Count == 0 && string.Equals(config["Extraction:AllowDemo"], "true", StringComparison.OrdinalIgnoreCase)) readers.Add(new DemoDocumentReader());
        return new AiExtractionOptions(readers, !string.Equals(config["Extraction:AutoOnUpload"], "false", StringComparison.OrdinalIgnoreCase));

        static string? Key(IConfiguration c, string setting, string env) =>
            c[setting] is { Length: > 0 } v ? v : c[env] is { Length: > 0 } e ? e : null;
    }

    public static void AddPlatform(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        var config = builder.Configuration;

        services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        });
        services.AddProblemDetails();

        var mode = config["Store:Mode"] ?? "InMemory";
        if (string.Equals(mode, "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            var cs = config.GetConnectionString("Platform");
            if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("ConnectionStrings:Platform is required when Store:Mode is Postgres.");
            services.AddSingleton(NpgsqlDataSource.Create(cs));
            services.AddSingleton<IPlatformStore, PostgresStore>();
            services.AddSingleton<MigrationRunner>();
            var root = config["Storage:Root"] ?? "data/files";
            services.AddSingleton<IFileStorage>(new LocalFileStorage(root));
        }
        else
        {
            services.AddSingleton<IPlatformStore, InMemoryStore>();
            services.AddSingleton<IFileStorage, InMemoryFileStorage>();
        }

        services.AddSingleton<IClock, Platform.Infrastructure.Services.SystemClock>();
        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
        services.AddSingleton<IStatementExcelWriter, StatementExcelWriter>();
        services.AddSingleton(new PlatformOptions(CurrencyRegistry.Default));
        services.AddScoped<AuthService>();
        services.AddScoped<MerchantsService>();
        services.AddScoped<RatesService>();
        services.AddScoped<LedgerService>();
        services.AddScoped<ConversionsService>();
        services.AddSingleton(BuildAiOptions(config));
        services.AddSingleton<AiExtractionService>();
        services.AddSingleton<ExtractionWorker>();
        services.AddSingleton<IExtractionQueue>(sp => sp.GetRequiredService<ExtractionWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<ExtractionWorker>());
        services.AddScoped<DocumentsService>();
        services.AddScoped<StatementsService>();
        services.AddScoped<AuditService>();

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "platform.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = string.Equals(config["Auth:CookieSecure"], "SameAsRequest", StringComparison.OrdinalIgnoreCase)
                ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromHours(12);
            o.SlidingExpiration = true;
            // An API answers 401/403; it never redirects to a login page.
            o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            o.Events.OnValidatePrincipal = ValidateUserStillActive;
        });
        services.AddAuthorizationBuilder().SetFallbackPolicy(null);

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(LoginLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = config.GetValue("Auth:LoginPerMinute", 5), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
    }

    /// <summary>A disabled user loses access on the next request, not when the cookie expires.</summary>
    private static async Task ValidateUserStillActive(CookieValidatePrincipalContext context)
    {
        if (context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) is not { } raw || !Guid.TryParse(raw, out var id))
        {
            context.RejectPrincipal();
            return;
        }
        var auth = context.HttpContext.RequestServices.GetRequiredService<AuthService>();
        if (await auth.GetAsync(new UserId(id), context.HttpContext.RequestAborted) is null)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }

    public static UserId UserId(this ClaimsPrincipal user) =>
        new(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException()));

    /// <summary>CSRF defence in depth (with SameSite=Strict): writes must come from script, which can set this header; plain forms cannot.</summary>
    public static IApplicationBuilder UseWriteHeaderCheck(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var method = context.Request.Method;
        var isWrite = !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method));
        if (isWrite && context.Request.Path.StartsWithSegments("/api")
            && !string.Equals(context.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.Ordinal))
        {
            await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Missing X-Requested-With header.",
                extensions: new Dictionary<string, object?> { ["code"] = "HTTP.MissingWriteHeader" }).ExecuteAsync(context);
            return;
        }
        await next();
    });

    /// <summary>Domain codes become problem+json: not found → 404, idempotency conflicts → 409, auth → 401, other rule breaks → 422.</summary>
    public static IApplicationBuilder UseDomainErrors(this IApplicationBuilder app) => app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (status, code, title) = error switch
        {
            NotFoundException e => (404, "NOT_FOUND", e.Message),
            AuthenticationFailedException e => (401, e.Code, "Authentication failed."),
            DomainException e when e.Code.StartsWith("L08", StringComparison.Ordinal) || e.Code == "DB.Retry" => (409, e.Code, e.Error.Message),
            DomainException e when e.Code is "CONV.PaymentAlreadySettled" or "L04.AlreadyReversed" or "L07.DuplicateSource" or "L09.DuplicateOpeningBalance" =>
                (409, e.Code, e.Error.Message),
            DomainException e => (422, e.Code, e.Error.Message),
            BadHttpRequestException e => (e.StatusCode, "HTTP.BadRequest", "The request could not be read."),
            _ => (500, "SERVER.Error", "Unexpected error."),
        };
        if (status == 500)
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Platform.Api").LogError(error, "Unhandled error");
        context.Response.StatusCode = status;
        await Results.Problem(new ProblemDetails { Status = status, Title = title, Extensions = { ["code"] = code } }).ExecuteAsync(context);
    }));

    public static async Task InitializeAsync(this WebApplication app)
    {
        if (app.Services.GetService<MigrationRunner>() is { } runner) await runner.MigrateAsync();

        var email = app.Configuration["Admin:Email"];
        var password = app.Configuration["Admin:Password"];
        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password))
        {
            await using var scope = app.Services.CreateAsyncScope();
            var created = await scope.ServiceProvider.GetRequiredService<AuthService>()
                .EnsureAdminAsync(email, password, app.Configuration["Admin:DisplayName"] ?? "مدير المنصة");
            if (created) app.Logger.LogInformation("Platform administrator created.");
        }
    }
}
