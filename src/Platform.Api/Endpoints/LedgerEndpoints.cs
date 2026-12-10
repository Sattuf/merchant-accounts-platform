using System.Security.Claims;
using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Api.Endpoints;

public sealed record AliasRequest(string Alias);

internal static class LedgerEndpoints
{
    private static string? Key(HttpRequest r) => r.Headers["Idempotency-Key"].FirstOrDefault() is { Length: > 0 } k ? k : null;

    public static void MapLedger(this RouteGroupBuilder api)
    {
        // ───── Rates ─────
        api.MapGet("/rates", (RatesService s, CancellationToken ct) => s.LatestAsync(ct));
        api.MapGet("/rates/history", (string? pair, int? limit, RatesService s, CancellationToken ct) => s.HistoryAsync(pair, Math.Clamp(limit ?? 50, 1, 500), ct));
        api.MapPost("/rates", (EnterQuoteRequest r, ClaimsPrincipal u, RatesService s, CancellationToken ct) => s.EnterAsync(r, u.UserId(), ct));
        api.MapPost("/rates/{id:guid}/supersede", (Guid id, SupersedeQuoteRequest r, ClaimsPrincipal u, RatesService s, CancellationToken ct) =>
            s.SupersedeAsync(new RateQuoteId(id), r, u.UserId(), ct));

        // ───── Merchants and parties ─────
        api.MapGet("/merchants", (MerchantsService s, CancellationToken ct) => s.ListAsync(ct));
        api.MapPost("/merchants", (CreateMerchantRequest r, ClaimsPrincipal u, MerchantsService s, CancellationToken ct) => s.CreateAsync(r, u.UserId(), ct));
        var m = api.MapGroup("/merchants/{m:guid}");
        m.MapGet("", (Guid m, MerchantsService s, CancellationToken ct) => s.GetAsync(new MerchantId(m), ct));
        m.MapPut("", (Guid m, UpdateMerchantRequest r, ClaimsPrincipal u, MerchantsService s, CancellationToken ct) => s.UpdateAsync(new MerchantId(m), r, u.UserId(), ct));
        m.MapGet("/parties", (Guid m, string? search, MerchantsService s, CancellationToken ct) => s.ListPartiesAsync(new MerchantId(m), search, ct));
        m.MapPost("/parties", (Guid m, CreatePartyRequest r, ClaimsPrincipal u, MerchantsService s, CancellationToken ct) => s.CreatePartyAsync(new MerchantId(m), r, u.UserId(), ct));
        m.MapGet("/parties/{p:guid}", (Guid m, Guid p, LedgerService s, CancellationToken ct) => s.GetPartyAsync(new MerchantId(m), new PartyId(p), ct));
        m.MapPut("/parties/{p:guid}", (Guid m, Guid p, UpdatePartyRequest r, ClaimsPrincipal u, MerchantsService s, CancellationToken ct) =>
            s.UpdatePartyAsync(new MerchantId(m), new PartyId(p), r, u.UserId(), ct));
        m.MapPost("/parties/{p:guid}/aliases", (Guid m, Guid p, AliasRequest r, ClaimsPrincipal u, MerchantsService s, CancellationToken ct) =>
            s.AddAliasAsync(new MerchantId(m), new PartyId(p), r.Alias ?? "", u.UserId(), ct));
        m.MapGet("/parties/{p:guid}/balances", (Guid m, Guid p, string? from, string? to, LedgerService s, CancellationToken ct) =>
            s.BalancesAsync(new MerchantId(m), new PartyId(p), from, to, ct));
        m.MapGet("/parties/{p:guid}/transactions", async (Guid m, Guid p, LedgerService s, CancellationToken ct) =>
            (await s.GetPartyAsync(new MerchantId(m), new PartyId(p), ct)).Transactions);

        // ───── Transactions ─────
        m.MapPost("/transactions", (Guid m, CreateTransactionRequest r, HttpRequest req, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
            s.CreateAsync(new MerchantId(m), r, Key(req), u.UserId(), ct));
        m.MapPut("/transactions/{t:guid}", (Guid m, Guid t, UpdateTransactionRequest r, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
            s.UpdateAsync(new MerchantId(m), new TransactionId(t), r, u.UserId(), ct));
        m.MapDelete("/transactions/{t:guid}", async (Guid m, Guid t, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(new MerchantId(m), new TransactionId(t), u.UserId(), ct);
            return Results.NoContent();
        });
        m.MapPost("/transactions/{t:guid}/post", (Guid m, Guid t, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
            s.PostAsync(new MerchantId(m), new TransactionId(t), u.UserId(), ct));
        m.MapPost("/transactions/{t:guid}/reverse", (Guid m, Guid t, ReverseRequest r, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
            s.ReverseAsync(new MerchantId(m), new TransactionId(t), r, u.UserId(), ct));
        m.MapPost("/transactions/{t:guid}/documents/{d:guid}", (Guid m, Guid t, Guid d, ClaimsPrincipal u, LedgerService s, CancellationToken ct) =>
            s.AttachDocumentAsync(new MerchantId(m), new TransactionId(t), new DocumentId(d), u.UserId(), ct));

        // ───── Conversions ─────
        m.MapPost("/conversions/preview", (Guid m, ConversionRequest r, ConversionsService s, CancellationToken ct) => s.PreviewAsync(new MerchantId(m), r, ct));
        m.MapPost("/conversions", (Guid m, ConversionRequest r, HttpRequest req, ClaimsPrincipal u, ConversionsService s, CancellationToken ct) =>
            s.CreateAsync(new MerchantId(m), r, Key(req), u.UserId(), ct));
        m.MapPost("/conversions/{c:guid}/reverse", (Guid m, Guid c, ReverseRequest r, ClaimsPrincipal u, ConversionsService s, CancellationToken ct) =>
            s.ReverseAsync(new MerchantId(m), new ConversionId(c), r, u.UserId(), ct));

        // ───── Statements ─────
        m.MapGet("/parties/{p:guid}/statements", (Guid m, Guid p, StatementsService s, CancellationToken ct) => s.ListAsync(new MerchantId(m), new PartyId(p), ct));
        m.MapPost("/parties/{p:guid}/statements", (Guid m, Guid p, GenerateStatementRequest r, ClaimsPrincipal u, StatementsService s, CancellationToken ct) =>
            s.GenerateAsync(new MerchantId(m), new PartyId(p), r, u.UserId(), ct));
        m.MapGet("/statements/{st:guid}", (Guid m, Guid st, StatementsService s, CancellationToken ct) => s.GetAsync(new MerchantId(m), new StatementId(st), ct));
        m.MapGet("/statements/{st:guid}/xlsx", async (Guid m, Guid st, ClaimsPrincipal u, StatementsService s, CancellationToken ct) =>
        {
            var file = await s.ExportExcelAsync(new MerchantId(m), new StatementId(st), u.UserId(), ct);
            return Results.File(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.FileName);
        });
        m.MapPost("/statements/{st:guid}/delivered", (Guid m, Guid st, ClaimsPrincipal u, StatementsService s, CancellationToken ct) =>
            s.MarkDeliveredAsync(new MerchantId(m), new StatementId(st), u.UserId(), ct));
        m.MapPost("/statements/{st:guid}/supersede", (Guid m, Guid st, ClaimsPrincipal u, StatementsService s, CancellationToken ct) =>
            s.SupersedeAsync(new MerchantId(m), new StatementId(st), u.UserId(), ct));

        api.MapGet("/audit", (Guid? merchantId, Guid? aggregateId, int? limit, AuditService s, CancellationToken ct) =>
            s.ListAsync(merchantId, aggregateId, Math.Clamp(limit ?? 100, 1, 500), ct));
    }
}
