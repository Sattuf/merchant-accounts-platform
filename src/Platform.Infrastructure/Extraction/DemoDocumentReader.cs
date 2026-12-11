using Platform.Application;

namespace Platform.Infrastructure.Extraction;

/// <summary>
/// Development only (Extraction:Providers = "demo"): answers with a fixed sample page after a short delay, so the review flow
/// can be tried without API keys or cost. It never looks at the file.
/// </summary>
public sealed class DemoDocumentReader : IDocumentReader
{
    public string Provider => "demo";

    public string Model => "sample-page";

    public async Task<PageReading> ReadAsync(ReadingRequest request, CancellationToken ct = default)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        var party = request.KnownPartyNames.FirstOrDefault() ?? "ابو محمد";
        Dictionary<string, decimal> C(decimal amount, decimal party) =>
            new() { ["party"] = party, ["type"] = 0.9m, ["direction"] = 0.9m, ["amount"] = amount, ["currency"] = 0.85m, ["date"] = 0.9m };
        return new PageReading("LedgerPage", request.Today,
        [
            new ReadEntry(1, 1, party, "CreditSale", "", "250", "USD", request.Today, "قماش", "", C(0.97m, 0.95m)),
            new ReadEntry(1, 2, party, "PaymentReceived", "", "1500", "TRY", request.Today, "دفعة", "", C(0.62m, 0.95m)),
            new ReadEntry(1, 3, "زبون غير معروف", "CreditSale", "", "٧٥", "", request.Today, "", "", C(0.9m, 0.55m)),
        ],
        [new ReadObservation("سطر مشطوب: ١٢٠ $", "سطر ملغى", "120", "USD", 1)]) { IssuerName = "محلات النموذج التجريبي" };
    }
}
