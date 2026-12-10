using Platform.Domain.Currency;
using Platform.Domain.Documents;
using Platform.Domain.Extraction;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Infrastructure.Persistence;

namespace Platform.Application.Tests;

/// <summary>Every value stored in a jsonb column must come back equal (snapshots are evidence; a lossy round trip corrupts them).</summary>
public sealed class DomainJsonTests
{
    private static void RoundTrip<T>(T value)
    {
        var json = DomainJson.Serialize(value);
        var back = DomainJson.Deserialize<T>(json);
        Assert.Equal(json, DomainJson.Serialize(back));
    }

    private static readonly RateSnapshot Rate = new(new RateQuoteId(Guid.CreateVersion7()), new CurrencyPair(CurrencyCode.USD, CurrencyCode.TRY),
        RatePolicy.Mid, 34.10m, 34.00m, 34.20m, false, false, new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(3)));

    [Fact]
    public void Rate_snapshot_keeps_its_pair()
    {
        var back = DomainJson.Deserialize<RateSnapshot>(DomainJson.Serialize(Rate));
        Assert.Equal(Rate, back);
        Assert.Equal(CurrencyCode.TRY, back.Pair.Quote);
    }

    [Fact]
    public void Statement_snapshot_round_trips()
    {
        var line = new StatementLine(new TransactionId(Guid.CreateVersion7()), new BusinessDate(new DateOnly(2026, 12, 1)), TransactionType.CreditSale, "قماش", 100m, 0m, 100m);
        var snapshot = new StatementSnapshot(
            [new StatementCurrencySection(CurrencyCode.USD, 0m, [line], 100m)],
            new ConsolidatedEquivalent(CurrencyCode.USD, 200.29m, [new ConsolidationLine(CurrencyCode.TRY, 3420m, Rate, 100.29m)], "للاطلاع"));
        RoundTrip(snapshot);
    }

    [Fact]
    public void Lines_stages_items_and_boxes_round_trip()
    {
        RoundTrip(new List<TransactionLine> { new("قماش", 2m, "متر", 10.5m, 21m), new("خيط") });
        RoundTrip(new List<ProcessingStage> { new("manual", true, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1)) });
        RoundTrip(new List<ExtractedInvoiceItem> { new("قماش", 1m, null, 5m, 5m) });
        var box = DomainJson.Deserialize<BoundingBox>(DomainJson.Serialize(new BoundingBox(0.1m, 0.2m, 0.3m, 0.4m)));
        Assert.Equal(new BoundingBox(0.1m, 0.2m, 0.3m, 0.4m), box);
        Assert.Contains("\"w\":0.3", DomainJson.Serialize(box));
    }

    [Fact]
    public void Invalid_stored_values_are_not_silently_accepted()
    {
        Assert.Throws<DomainException>(() => DomainJson.Deserialize<CurrencyPair>("{\"base\":\"USD\",\"quote\":\"USD\"}"));
        Assert.Throws<DomainException>(() => DomainJson.Deserialize<Money>("{\"amount\":-1,\"currency\":\"USD\"}"));
    }
}
