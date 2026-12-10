using Platform.Domain.Currency;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Tests;

public class CurrencyTests
{
    private static ExchangeRateQuote Quote(decimal buy = 34.00m, decimal sell = 34.20m, CurrencyPair? pair = null) =>
        ExchangeRateQuote.Enter(pair ?? F.UsdTry, buy, sell, F.Now, F.Accountant, F.Now);

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(34.2, 34.0)]
    public void INV_C03_QuoteRequiresSellAtLeastBuyAboveZero(decimal buy, decimal sell) =>
        F.Throws("C03.InvalidQuote", () => Quote(buy, sell));

    [Fact]
    public void Quote_with_equal_buy_and_sell_is_valid_and_raises_event()
    {
        var quote = Quote(34.1m, 34.1m);
        Assert.IsType<RateQuoteEntered>(Assert.Single(quote.DomainEvents));
    }

    [Fact]
    public void Old_or_unspecified_syp_is_never_quoted() =>
        F.Throws("RATE.PairNotQuoted", () => Quote(pair: new CurrencyPair(CurrencyCode.USD, CurrencyCode.SYP_OLD)));

    [Fact]
    public void Supersede_creates_a_new_quote_and_keeps_the_old_one()
    {
        var original = Quote();
        var replacement = original.Supersede(34.05m, 34.25m, F.Now, F.Accountant, F.Now);

        Assert.Equal(replacement.Id, original.SupersededBy);
        Assert.False(original.IsActive);
        Assert.Equal(34.00m, original.BuyRate);
        Assert.True(replacement.IsActive);
        F.Throws("RATE.AlreadySuperseded", () => original.Supersede(1, 2, F.Now, F.Accountant, F.Now));
    }

    [Theory]
    [InlineData(RatePolicy.Buy, 34.00)]
    [InlineData(RatePolicy.Sell, 34.20)]
    [InlineData(RatePolicy.Mid, 34.10)]
    public void Resolver_applies_policy(RatePolicy policy, decimal expected)
    {
        var snapshot = RateResolver.Resolve(Quote().ToMarketQuote(), policy, ByDirectionMapping.Default, SettlementDirection.ReceivingFromParty)!;
        Assert.Equal(expected, snapshot.AppliedRate);
        Assert.Equal(34.00m, snapshot.MarketBuy);
        Assert.Equal(34.20m, snapshot.MarketSell);
        Assert.False(snapshot.IsOverride);
    }

    [Fact]
    public void Resolver_by_direction_uses_merchant_mapping()
    {
        var quote = Quote().ToMarketQuote();
        var defaults = ByDirectionMapping.Default; // receive → sell, pay → buy
        Assert.Equal(34.20m, RateResolver.Resolve(quote, RatePolicy.ByDirection, defaults, SettlementDirection.ReceivingFromParty)!.AppliedRate);
        Assert.Equal(34.00m, RateResolver.Resolve(quote, RatePolicy.ByDirection, defaults, SettlementDirection.PayingToParty)!.AppliedRate);

        var inverted = new ByDirectionMapping(RateSide.Buy, RateSide.Sell);
        Assert.Equal(34.00m, RateResolver.Resolve(quote, RatePolicy.ByDirection, inverted, SettlementDirection.ReceivingFromParty)!.AppliedRate);
    }

    [Fact]
    public void Resolver_manual_policy_suggests_nothing_and_override_is_required()
    {
        Assert.Null(RateResolver.Resolve(Quote().ToMarketQuote(), RatePolicy.Manual, ByDirectionMapping.Default, SettlementDirection.PayingToParty));
        var manual = RateSnapshot.Override(F.UsdTry, 34.15m, RatePolicy.Manual, F.Now);
        Assert.True(manual.IsOverride);
        F.Throws("RATE.ManualNeedsOverride", () => _ = new RateSnapshot(null, F.UsdTry, RatePolicy.Manual, 34m, null, null, false, false, F.Now));
    }

    [Fact]
    public void Party_policy_overrides_merchant_default_and_change_raises_event()
    {
        var merchant = Merchant.Create("م", F.Accountant, F.Now, MerchantSettings.Default with { DefaultRatePolicy = RatePolicy.Sell });
        var party = Party.Create(merchant.Id, "أحمد", PartyRole.Customer, F.Now);
        Assert.Equal(RatePolicy.Sell, party.EffectiveRatePolicy(merchant.Settings));

        party.ChangeRatePolicy(RatePolicy.Buy, F.Now);
        Assert.Equal(RatePolicy.Buy, party.EffectiveRatePolicy(merchant.Settings));
        Assert.Contains(party.DomainEvents, e => e is PartyRatePolicyChanged { Previous: null, Current: RatePolicy.Buy });

        party.ChangeRatePolicy(null, F.Now);
        Assert.Equal(RatePolicy.Sell, party.EffectiveRatePolicy(merchant.Settings));
    }

    [Fact]
    public void Cross_rate_TRY_SYP_is_derived_and_marked()
    {
        var usdTry = Quote(34m, 35m).ToMarketQuote();
        var usdSyp = ExchangeRateQuote.Enter(F.UsdSyp, 11_900m, 12_000m, F.Now, F.Accountant, F.Now).ToMarketQuote();

        var cross = RateResolver.DeriveCross(usdTry, usdSyp);

        Assert.Equal(new CurrencyPair(CurrencyCode.TRY, CurrencyCode.SYP), cross.Pair);
        Assert.True(cross.IsDerived);
        Assert.Equal(decimal.Round(11_900m / 35m, 8, MidpointRounding.AwayFromZero), cross.Buy);
        Assert.Equal(decimal.Round(12_000m / 34m, 8, MidpointRounding.AwayFromZero), cross.Sell);
        Assert.True(cross.Sell >= cross.Buy);
        Assert.True(RateResolver.Resolve(cross, RatePolicy.Mid, ByDirectionMapping.Default, SettlementDirection.PayingToParty)!.IsDerived);
    }
}

public class PartyTests
{
    [Fact]
    public void Same_person_at_two_merchants_is_two_parties()
    {
        var a = Party.Create(F.Merchant("أ").Id, "أحمد", PartyRole.Customer, F.Now);
        var b = Party.Create(F.Merchant("ب").Id, "أحمد", PartyRole.Customer, F.Now);
        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.MerchantId, b.MerchantId);
    }

    [Theory]
    [InlineData("أحمد", "احمد")]
    [InlineData("فاطمة", "فاطمه")]
    [InlineData("مصطفى", "مصطفي")]
    [InlineData("مُحَمَّد", "محمد")]
    [InlineData("أبو   علي", "ابو علي")]
    [InlineData("محـــمد", "محمد")]
    public void Arabic_name_normalization_matches_common_spellings(string written, string expected) =>
        Assert.Equal(expected, Party.NormalizeName(written));

    [Fact]
    public void Aliases_deduplicate_after_normalization()
    {
        var party = Party.Create(F.Merchant().Id, "أحمد", PartyRole.Customer | PartyRole.Supplier, F.Now);
        party.AddAlias("احمد");
        party.AddAlias("أبو خالد");
        Assert.Equal(2, party.Aliases.Count);
        Assert.True(party.IsKnownAs("ابو خالد"));
    }

    [Fact]
    public void Party_requires_name_and_role()
    {
        var merchant = F.Merchant();
        F.Throws("PARTY.NameRequired", () => Party.Create(merchant.Id, " ", PartyRole.Customer, F.Now));
        F.Throws("PARTY.InvalidRoles", () => Party.Create(merchant.Id, "x", 0, F.Now));
        F.Throws("MERCHANT.NameRequired", () => Merchant.Create("", F.Accountant, F.Now));
    }
}
