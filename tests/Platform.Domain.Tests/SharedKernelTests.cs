using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class SharedKernelTests
{
    [Fact]
    public void INV_C01_CannotAddOrCompareDifferentCurrencies()
    {
        F.Throws("C01.CurrencyMismatch", () => _ = F.Usd(10) + F.Try(5));
        F.Throws("C01.CurrencyMismatch", () => _ = F.Usd(10) - F.Try(5));
        F.Throws("C01.CurrencyMismatch", () => _ = F.Usd(10) > F.Try(5));
        F.Throws("C01.CurrencyMismatch", () => SignedBalance.Zero(CurrencyCode.USD).Apply(EntryDirection.Debit, F.Try(1)));
        Assert.Equal(F.Usd(15), F.Usd(10) + F.Usd(5));
    }

    [Fact]
    public void INV_C02_MoneyIsNeverNegative()
    {
        F.Throws("C02.NegativeAmount", () => _ = new Money(-1, CurrencyCode.USD));
        F.Throws("C02.NegativeAmount", () => _ = F.Usd(5) - F.Usd(6));
    }

    [Fact]
    public void Money_rejects_more_than_four_decimals_and_unknown_currency()
    {
        F.Throws("MONEY.TooPrecise", () => _ = new Money(1.00001m, CurrencyCode.USD));
        F.Throws("CUR.Unknown", () => _ = new Money(1, (CurrencyCode)99));
        Assert.Equal(1.0001m, new Money(1.0001m, CurrencyCode.USD).Amount);
    }

    [Theory]
    [InlineData(CurrencyCode.USD, 2)]
    [InlineData(CurrencyCode.TRY, 2)]
    [InlineData(CurrencyCode.SYP, 2)]
    [InlineData(CurrencyCode.SYP_OLD, 0)]
    public void Registry_defines_decimals_per_currency(CurrencyCode code, int decimals) =>
        Assert.Equal(decimals, CurrencyRegistry.Default.Decimals(code));

    [Fact]
    public void Registry_rounds_away_from_zero_and_SYP_decimals_are_configurable()
    {
        Assert.Equal(2.35m, CurrencyRegistry.Default.Round(2.345m, CurrencyCode.USD));
        Assert.Equal(3m, CurrencyRegistry.Default.Round(2.5m, CurrencyCode.SYP_OLD));
        Assert.Equal(0, new CurrencyRegistry(newSypDecimals: 0).Decimals(CurrencyCode.SYP));
        Assert.False(CurrencyRegistry.Default.IsPostable(CurrencyCode.SYP_UNSPECIFIED));
    }

    [Fact]
    public void Signed_balance_debit_is_positive_credit_negative()
    {
        var balance = SignedBalance.Zero(CurrencyCode.USD)
            .Apply(EntryDirection.Debit, F.Usd(100))
            .Apply(EntryDirection.Credit, F.Usd(30));
        Assert.Equal(70m, balance.Value);
        Assert.Equal((EntryDirection.Credit, F.Usd(5)), new SignedBalance(-5, CurrencyCode.USD).Split());
    }

    [Fact]
    public void Ids_reject_empty_guid()
    {
        F.Throws("ID.Empty", () => _ = new PartyId(Guid.Empty));
        Assert.NotEqual(PartyId.New(), PartyId.New());
    }

    [Fact]
    public void Value_objects_validate_themselves()
    {
        F.Throws("HASH.Invalid", () => _ = new Sha256Hash("ABC"));
        F.Throws("HASH.Invalid", () => _ = new Sha256Hash(new string('A', 64)));
        _ = new Sha256Hash(new string('a', 64));
        F.Throws("PAGE.Invalid", () => _ = new PageReference(DocumentId.New(), 0));
        F.Throws("BBOX.Invalid", () => _ = new BoundingBox(0.5m, 0.5m, 0.6m, 0.1m));
        F.Throws("CONF.Invalid", () => _ = new Confidence(1.1m, ConfidenceSource.Model));
        F.Throws("IDEM.TooLong", () => _ = new IdempotencyKey(new string('k', 129)));
        F.Throws("IDEM.Empty", () => _ = new IdempotencyKey("  "));
        F.Throws("PAIR.Same", () => _ = new CurrencyPair(CurrencyCode.USD, CurrencyCode.USD));
    }

    [Fact]
    public void Domain_events_are_collected_and_cleared()
    {
        var merchant = F.Merchant();
        Assert.Single(merchant.DomainEvents);
        merchant.ClearDomainEvents();
        Assert.Empty(merchant.DomainEvents);
    }
}
