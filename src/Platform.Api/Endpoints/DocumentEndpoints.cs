using System.Security.Claims;
using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Api.Endpoints;

internal static class DocumentEndpoints
{
    public static void MapDocuments(this RouteGroupBuilder api)
    {
        var docs = api.MapGroup("/documents");
        docs.MapGet("", (string? status, Guid? merchantId, DocumentsService s, CancellationToken ct) => s.ListAsync(status, merchantId, ct));
        docs.MapPost("", async (HttpRequest request, ClaimsPrincipal u, DocumentsService s, PlatformOptions options, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.Problem(statusCode: 400, title: "Expected multipart/form-data.", extensions: Code("HTTP.BadRequest"));
            var form = await request.ReadFormAsync(ct);
            if (form.Files.GetFile("file") is not { } file) return Results.Problem(statusCode: 400, title: "Missing file.", extensions: Code("HTTP.BadRequest"));
            if (file.Length > options.MaxUploadBytes) return Results.Problem(statusCode: 413, title: "File too large.", extensions: Code("DOC.TooLarge"));
            Guid? merchantId = Guid.TryParse(form["merchantId"], out var mid) ? mid : null;
            await using var stream = file.OpenReadStream();
            var view = await s.UploadAsync(stream, file.FileName, merchantId, "Upload", u.UserId(), ct);
            return Results.Created($"/api/v1/documents/{view.Id}", view);
        }).DisableAntiforgery();

        api.MapGet("/ai/status", (AiExtractionService s) => s.Status());

        var d = docs.MapGroup("/{d:guid}");
        d.MapPost("/ai-extraction", async (Guid d, ClaimsPrincipal u, AiExtractionService s, IExtractionQueue queue, CancellationToken ct) =>
        {
            var view = await s.RequestAsync(new DocumentId(d), u.UserId(), ct);
            queue.Enqueue(new DocumentId(d));
            return Results.Accepted($"/api/v1/documents/{d}", view);
        });
        d.MapGet("", (Guid d, DocumentsService s, CancellationToken ct) => s.GetAsync(new DocumentId(d), ct));
        d.MapGet("/file", async (Guid d, DocumentsService s, CancellationToken ct) =>
        {
            var file = await s.OpenFileAsync(new DocumentId(d), ct);
            return Results.Stream(file.Content, file.MimeType, enableRangeProcessing: true);
        });
        d.MapPost("/assign", (Guid d, AssignRequest r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.AssignAsync(new DocumentId(d), r, u.UserId(), ct));
        d.MapPost("/cancel", (Guid d, ReasonRequest r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.CancelAsync(new DocumentId(d), r, u.UserId(), ct));
        d.MapPost("/duplicate", (Guid d, DuplicateDecision r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.ResolveDuplicateAsync(new DocumentId(d), r, u.UserId(), ct));
        d.MapPost("/manual-extraction", (Guid d, ManualExtractionRequest r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.ManualExtractionAsync(new DocumentId(d), r, u.UserId(), ct));
        d.MapPost("/review/start", (Guid d, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.StartReviewAsync(new DocumentId(d), u.UserId(), ct));
        d.MapPost("/approve", (Guid d, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.ApproveAsync(new DocumentId(d), u.UserId(), ct));
        d.MapPost("/reject", (Guid d, ReasonRequest r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) => s.RejectAsync(new DocumentId(d), r, u.UserId(), ct));
        d.MapPost("/observations/{o:guid}/entry", (Guid d, Guid o, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.EntryFromObservationAsync(new DocumentId(d), new ObservationId(o), u.UserId(), ct));

        var e = d.MapGroup("/entries/{e:guid}");
        e.MapPost("/party", (Guid d, Guid e, PartyChoice r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.ChoosePartyAsync(new DocumentId(d), new ExtractedEntryId(e), r, u.UserId(), ct));
        e.MapPost("/fields/{f}/confirm", (Guid d, Guid e, string f, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.ConfirmFieldAsync(new DocumentId(d), new ExtractedEntryId(e), f, u.UserId(), ct));
        e.MapPost("/fields/{f}/correct", (Guid d, Guid e, string f, FieldCorrection r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.CorrectFieldAsync(new DocumentId(d), new ExtractedEntryId(e), f, r, u.UserId(), ct));
        e.MapPost("/confirm-all", (Guid d, Guid e, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.ConfirmAllAsync(new DocumentId(d), new ExtractedEntryId(e), u.UserId(), ct));
        e.MapPost("/approve", (Guid d, Guid e, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.ApproveEntryAsync(new DocumentId(d), new ExtractedEntryId(e), u.UserId(), ct));
        e.MapPost("/reject", (Guid d, Guid e, ReasonRequest r, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.RejectEntryAsync(new DocumentId(d), new ExtractedEntryId(e), r, u.UserId(), ct));
        e.MapPost("/ignore", (Guid d, Guid e, ClaimsPrincipal u, DocumentsService s, CancellationToken ct) =>
            s.IgnoreEntryAsync(new DocumentId(d), new ExtractedEntryId(e), u.UserId(), ct));
    }

    private static Dictionary<string, object?> Code(string code) => new() { ["code"] = code };
}
