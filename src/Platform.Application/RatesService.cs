using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

public sealed record EnterQuoteRequest(string Base, string Quote, string Buy, string Sell, DateTimeOffset? QuotedAt);

public sealed record SupersedeQuoteRequest(string Buy, string Sell, DateTimeOffset? QuotedAt);

/// <summary>Market pairs in the order the Damascus market quotes them. A rate is Quote units per one Base unit.</summary>
public static class MarketPairs
{
    public static readonly CurrencyPair UsdTry = new(CurrencyCode.USD, CurrencyCode.TRY);
    public static readonly CurrencyPair UsdSyp = new(CurrencyCode.USD, CurrencyCode.SYP);
    public static readonly CurrencyPair TrySyp = new(CurrencyCode.TRY, CurrencyCode.SYP);
    public static readonly IReadOnlyList<CurrencyPair> All = [UsdTry, UsdSyp, TrySyp];

    /// <summary>The market pair converting between two currencies, in canonical orientation.</summary>
    public static CurrencyPair For(CurrencyCode a, CurrencyCode b) =>
        All.FirstOrDefault(p => p.Involves(a, b)) is { } pair && pair.Base != pair.Quote
            ? pair
            : throw new DomainException(new("RATE.PairNotQuoted", $"No market pair converts {a} and {b}."));
}

internal static class RateBook
{
    /// <summary>Latest active quote of the pair, or TRY/SYP derived from USD/TRY and USD/SYP when TRY/SYP is not quoted.</summary>
    public static async Task<MarketQuote?> LatestAsync(IStoreSession s, CurrencyPair pair, CancellationToken ct)
    {
        var direct = (await s.ListQuotesAsync(pair, activeOnly: true, limit: 1, ct)).FirstOrDefault();
        if (direct is not null) return direct.ToMarketQuote();
        if (pair != MarketPairs.TrySyp) return null;
        var usdTry = (await s.ListQuotesAsync(MarketPairs.UsdTry, true, 1, ct)).FirstOrDefault();
        var usdSyp = (await s.ListQuotesAsync(MarketPairs.UsdSyp, true, 1, ct)).FirstOrDefault();
        return usdTry is null || usdSyp is null ? null : RateResolver.DeriveCross(usdTry.ToMarketQuote(), usdSyp.ToMarketQuote());
    }
}

public sealed class RatesService(IPlatformStore store, IClock clock)
{
    public async Task<IReadOnlyList<QuoteView>> LatestAsync(CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var result = new List<QuoteView>();
        foreach (var pair in MarketPairs.All)
        {
            if (await RateBook.LatestAsync(s, pair, ct) is not { } quote) continue;
            if (quote.QuoteId is { } id && await s.GetQuoteAsync(id, ct) is { } stored) result.Add(stored.ToView());
            else result.Add(quote.ToView());
        }
        return result;
    }

    public async Task<IReadOnlyList<QuoteView>> HistoryAsync(string? pair, int limit, CancellationToken ct = default)
    {
        CurrencyPair? filter = null;
        if (!string.IsNullOrWhiteSpace(pair))
        {
            var parts = pair.Split('/', '-', '_');
            Guard.Against(parts.Length != 2, "INPUT.Invalid", "'pair' must look like USD/TRY.");
            filter = new CurrencyPair(Input.Enum<CurrencyCode>(parts[0], "pair"), Input.Enum<CurrencyCode>(parts[1], "pair"));
        }
        await using var s = await store.BeginAsync(null, ct);
        return (await s.ListQuotesAsync(filter, activeOnly: false, Math.Clamp(limit, 1, 500), ct)).Select(q => q.ToView()).ToList();
    }

    public async Task<QuoteView> EnterAsync(EnterQuoteRequest request, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        var pair = new CurrencyPair(Input.Enum<CurrencyCode>(request.Base, "base"), Input.Enum<CurrencyCode>(request.Quote, "quote"));
        Guard.Against(!MarketPairs.All.Contains(pair), "RATE.PairNotQuoted", "Enter rates as USD/TRY, USD/SYP or TRY/SYP.");
        var quotedAt = request.QuotedAt ?? clock.Now;
        Guard.Against(quotedAt > clock.Now.AddMinutes(5), "RATE.FutureQuote", "A quote cannot be in the future.");
        var quote = ExchangeRateQuote.Enter(pair, Input.Decimal(request.Buy, "buy"), Input.Decimal(request.Sell, "sell"), quotedAt, by, clock.Now);
        await using var s = await store.BeginAsync(by, ct);
        await s.AddQuoteAsync(quote, ct);
        await s.CommitAsync(ct);
        return quote.ToView();
    }

    public async Task<QuoteView> SupersedeAsync(RateQuoteId id, SupersedeQuoteRequest request, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var quote = await s.GetQuoteAsync(id, ct) ?? throw new NotFoundException("Quote");
        var quotedAt = request.QuotedAt ?? quote.QuotedAt;
        var replacement = quote.Supersede(Input.Decimal(request.Buy, "buy"), Input.Decimal(request.Sell, "sell"), quotedAt, by, clock.Now);
        await s.AddQuoteAsync(replacement, ct);
        await s.UpdateQuoteAsync(quote, ct);
        await s.CommitAsync(ct);
        return replacement.ToView();
    }
}
