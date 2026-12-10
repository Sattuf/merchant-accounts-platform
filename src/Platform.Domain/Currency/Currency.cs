using Platform.Domain.SharedKernel;

namespace Platform.Domain.Currency;

public enum RatePolicy
{
    Buy = 1,
    Sell = 2,
    Mid = 3,
    ByDirection = 4,
    Manual = 5,
}

public enum RateSide
{
    Buy = 1,
    Sell = 2,
}

public enum RateSource
{
    DamascusMarket = 1,
}

/// <summary>Which way money moves in the settlement, from the merchant's point of view.</summary>
public enum SettlementDirection
{
    ReceivingFromParty = 1,
    PayingToParty = 2,
}

/// <summary>For <see cref="RatePolicy.ByDirection"/>: which market side applies to each settlement direction. Set per merchant.</summary>
public sealed record ByDirectionMapping(RateSide OnReceive, RateSide OnPay)
{
    public static ByDirectionMapping Default { get; } = new(RateSide.Sell, RateSide.Buy);

    public RateSide For(SettlementDirection direction) =>
        direction == SettlementDirection.ReceivingFromParty ? OnReceive : OnPay;
}

/// <summary>A rate is always: how many units of <see cref="Quote"/> for one unit of <see cref="Base"/> (USD/TRY = 34.10).</summary>
public readonly record struct CurrencyPair
{
    public CurrencyCode Base { get; }
    public CurrencyCode Quote { get; }

    public CurrencyPair(CurrencyCode @base, CurrencyCode quote)
    {
        Guard.Against(@base == quote, "PAIR.Same", "A currency pair needs two different currencies.");
        Guard.Against(!Enum.IsDefined(@base) || !Enum.IsDefined(quote), "CUR.Unknown", "Unknown currency in pair.");
        Base = @base;
        Quote = quote;
    }

    public bool Involves(CurrencyCode a, CurrencyCode b) => (Base == a && Quote == b) || (Base == b && Quote == a);

    public override string ToString() => $"{Base}/{Quote}";
}

/// <summary>Buy/sell for a pair at a point in time; either a stored quote or a cross rate derived from two quotes.</summary>
public sealed record MarketQuote(RateQuoteId? QuoteId, CurrencyPair Pair, decimal Buy, decimal Sell, DateTimeOffset QuotedAt, bool IsDerived)
{
    public decimal Mid => decimal.Round((Buy + Sell) / 2m, CurrencyRegistry.MaxRateScale, MidpointRounding.AwayFromZero);
}

/// <summary>The frozen rate copied into a conversion at approval. Never changes afterwards.</summary>
public sealed record RateSnapshot
{
    public RateQuoteId? QuoteId { get; }
    public CurrencyPair Pair { get; }
    public RatePolicy Policy { get; }
    public decimal AppliedRate { get; }
    public decimal? MarketBuy { get; }
    public decimal? MarketSell { get; }
    public bool IsOverride { get; }
    public bool IsDerived { get; }
    public DateTimeOffset QuotedAt { get; }

    public RateSnapshot(RateQuoteId? quoteId, CurrencyPair pair, RatePolicy policy, decimal appliedRate,
        decimal? marketBuy, decimal? marketSell, bool isOverride, bool isDerived, DateTimeOffset quotedAt)
    {
        Guard.Against(appliedRate <= 0, "C03.InvalidRate", "Applied rate must be positive.");
        Guard.Against(!Guard.FitsScale(appliedRate, CurrencyRegistry.MaxRateScale), "RATE.TooPrecise",
            "Rates support at most 8 decimals.");
        Guard.Against(policy == RatePolicy.Manual && !isOverride, "RATE.ManualNeedsOverride",
            "A Manual policy snapshot must be an explicit override.");
        QuoteId = quoteId;
        Pair = pair;
        Policy = policy;
        AppliedRate = appliedRate;
        MarketBuy = marketBuy;
        MarketSell = marketSell;
        IsOverride = isOverride;
        IsDerived = isDerived;
        QuotedAt = Guard.Utc(quotedAt);
    }

    /// <summary>A rate typed by the accountant (required for <see cref="RatePolicy.Manual"/>, allowed for any policy).</summary>
    public static RateSnapshot Override(CurrencyPair pair, decimal rate, RatePolicy policy, DateTimeOffset at, MarketQuote? market = null) =>
        new(market?.QuoteId, pair, policy, rate, market?.Buy, market?.Sell, isOverride: true, market?.IsDerived ?? false, at);
}

/// <summary>Central rate table entry (D5). Not owned by a merchant. Corrections create a new quote; the old one stays.</summary>
public sealed class ExchangeRateQuote : AggregateRoot<RateQuoteId>
{
    public CurrencyPair Pair { get; private init; }
    public decimal BuyRate { get; private init; }
    public decimal SellRate { get; private init; }
    public DateTimeOffset QuotedAt { get; private init; }
    public RateSource Source { get; private init; }
    public UserId EnteredBy { get; private init; }
    public DateTimeOffset EnteredAt { get; private init; }
    public RateQuoteId? SupersededBy { get; private set; }

    private ExchangeRateQuote() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static ExchangeRateQuote Restore(RateQuoteId id, CurrencyPair pair, decimal buy, decimal sell, DateTimeOffset quotedAt,
        RateSource source, UserId enteredBy, DateTimeOffset enteredAt, RateQuoteId? supersededBy) =>
        new()
        {
            Id = id, Pair = pair, BuyRate = buy, SellRate = sell, QuotedAt = quotedAt, Source = source,
            EnteredBy = enteredBy, EnteredAt = enteredAt, SupersededBy = supersededBy,
        };

    public static ExchangeRateQuote Enter(CurrencyPair pair, decimal buyRate, decimal sellRate, DateTimeOffset quotedAt,
        UserId enteredBy, DateTimeOffset now, RateSource source = RateSource.DamascusMarket)
    {
        Guard.Against(buyRate <= 0 || sellRate < buyRate, "C03.InvalidQuote", "Quote requires sell >= buy > 0.");
        Guard.Against(!Guard.FitsScale(buyRate, CurrencyRegistry.MaxRateScale) || !Guard.FitsScale(sellRate, CurrencyRegistry.MaxRateScale),
            "RATE.TooPrecise", "Rates support at most 8 decimals.");
        Guard.Against(IsNotMarketTraded(pair.Base) || IsNotMarketTraded(pair.Quote), "RATE.PairNotQuoted",
            "SYP_OLD and SYP_UNSPECIFIED are never quoted by the market.");

        var quote = new ExchangeRateQuote
        {
            Id = RateQuoteId.New(),
            Pair = pair,
            BuyRate = buyRate,
            SellRate = sellRate,
            QuotedAt = Guard.Utc(quotedAt),
            Source = source,
            EnteredBy = enteredBy,
            EnteredAt = Guard.Utc(now),
        };
        quote.Raise(new RateQuoteEntered(quote.Id, pair, buyRate, sellRate, quote.QuotedAt, quote.EnteredAt));
        return quote;
    }

    /// <summary>Correct this quote: a new quote is created and this one is marked superseded.</summary>
    public ExchangeRateQuote Supersede(decimal buyRate, decimal sellRate, DateTimeOffset quotedAt, UserId enteredBy, DateTimeOffset now)
    {
        Guard.Against(SupersededBy is not null, "RATE.AlreadySuperseded", "This quote was already superseded.");
        var replacement = Enter(Pair, buyRate, sellRate, quotedAt, enteredBy, now, Source);
        SupersededBy = replacement.Id;
        Raise(new RateQuoteSuperseded(Id, replacement.Id, Guard.Utc(now)));
        return replacement;
    }

    public bool IsActive => SupersededBy is null;

    public MarketQuote ToMarketQuote() => new(Id, Pair, BuyRate, SellRate, QuotedAt, IsDerived: false);

    private static bool IsNotMarketTraded(CurrencyCode code) => code is CurrencyCode.SYP_OLD or CurrencyCode.SYP_UNSPECIFIED;
}

/// <summary>Pure: picks the applied rate from a market quote and the effective policy.</summary>
public static class RateResolver
{
    /// <returns>A suggested snapshot, or null for <see cref="RatePolicy.Manual"/> (the accountant must type the rate).</returns>
    public static RateSnapshot? Resolve(MarketQuote quote, RatePolicy policy, ByDirectionMapping mapping, SettlementDirection direction)
    {
        var side = policy switch
        {
            RatePolicy.Buy => RateSide.Buy,
            RatePolicy.Sell => RateSide.Sell,
            RatePolicy.ByDirection => mapping.For(direction),
            RatePolicy.Mid => (RateSide?)null,
            RatePolicy.Manual => null,
            _ => throw new DomainException(new("RATE.UnknownPolicy", $"Unknown policy {policy}.")),
        };
        if (policy == RatePolicy.Manual) return null;

        var rate = side switch
        {
            RateSide.Buy => quote.Buy,
            RateSide.Sell => quote.Sell,
            _ => quote.Mid,
        };
        return new RateSnapshot(quote.QuoteId, quote.Pair, policy, rate, quote.Buy, quote.Sell,
            isOverride: false, quote.IsDerived, quote.QuotedAt);
    }

    /// <summary>Party policy wins; otherwise the merchant default (changes apply to new transactions only).</summary>
    public static RatePolicy Effective(RatePolicy? partyPolicy, RatePolicy merchantDefault) => partyPolicy ?? merchantDefault;

    /// <summary>
    /// Derives TRY/SYP from USD/TRY and USD/SYP when the market did not quote it.
    /// Conservative spread: buy = USD/SYP.buy ÷ USD/TRY.sell, sell = USD/SYP.sell ÷ USD/TRY.buy.
    /// </summary>
    public static MarketQuote DeriveCross(MarketQuote usdTry, MarketQuote usdSyp)
    {
        Guard.Against(usdTry.Pair != new CurrencyPair(CurrencyCode.USD, CurrencyCode.TRY), "RATE.CrossInput", "First quote must be USD/TRY.");
        Guard.Against(usdSyp.Pair != new CurrencyPair(CurrencyCode.USD, CurrencyCode.SYP), "RATE.CrossInput", "Second quote must be USD/SYP.");
        const int scale = CurrencyRegistry.MaxRateScale;
        var buy = decimal.Round(usdSyp.Buy / usdTry.Sell, scale, MidpointRounding.AwayFromZero);
        var sell = decimal.Round(usdSyp.Sell / usdTry.Buy, scale, MidpointRounding.AwayFromZero);
        var quotedAt = usdTry.QuotedAt < usdSyp.QuotedAt ? usdTry.QuotedAt : usdSyp.QuotedAt;
        return new MarketQuote(null, new CurrencyPair(CurrencyCode.TRY, CurrencyCode.SYP), buy, sell, quotedAt, IsDerived: true);
    }
}

public sealed record RateQuoteEntered(RateQuoteId QuoteId, CurrencyPair Pair, decimal Buy, decimal Sell, DateTimeOffset QuotedAt, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record RateQuoteSuperseded(RateQuoteId QuoteId, RateQuoteId ReplacementId, DateTimeOffset OccurredAt) : IDomainEvent;
