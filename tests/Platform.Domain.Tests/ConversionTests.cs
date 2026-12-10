using Platform.Domain.Currency;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tests;

public class ConversionTests
{
    [Fact]
    public void Acceptance_Ahmad_owes_100_USD_and_pays_3410_TRY_at_34_10()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(1));
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        Assert.Equal(-3_410m, book.Balance(CurrencyCode.TRY));

        var conversion = book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), payment: payment);

        Assert.Equal(F.Usd(100), conversion.Target);
        Assert.Equal((EntryDirection.Debit, F.Try(3_410)), (conversion.SourceLeg.Direction, conversion.SourceLeg.Amount));
        Assert.Equal((EntryDirection.Credit, F.Usd(100)), (conversion.TargetLeg.Direction, conversion.TargetLeg.Amount));
        Assert.Equal(0m, book.Balance(CurrencyCode.TRY));
        Assert.Equal(0m, book.Balance(CurrencyCode.USD));
        Assert.Equal("سُدِّد 100.00 $ بـ 3,410.00 ل.ت بسعر 34.10 (USD/TRY) بتاريخ 10/12/2026", conversion.Description);
        Assert.Equal(payment.Id, conversion.RelatedPaymentId);
        Assert.Contains(conversion.DomainEvents, e => e is CurrencyConversionPosted);
    }

    [Fact]
    public void INV_C05_RedenominationIsAlwaysHundredToOne()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.SypOld(50_000), F.Day(1));

        F.Throws("C05.FixedRatio", () => book.Convert(F.SypOld(50_000), CurrencyCode.SYP, EntryDirection.Debit,
            F.Rate(new CurrencyPair(CurrencyCode.SYP, CurrencyCode.SYP_OLD), 90m), ConversionKind.Redenomination));
        F.Throws("C05.RedenominationPair", () => book.Convert(F.SypOld(50_000), CurrencyCode.USD, EntryDirection.Debit,
            null, ConversionKind.Redenomination));

        var move = book.Convert(F.SypOld(50_000), CurrencyCode.SYP, EntryDirection.Debit, null, ConversionKind.Redenomination);
        Assert.Equal(F.Syp(500), move.Target);
        Assert.Null(move.Rate);
        Assert.Equal(0m, book.Balance(CurrencyCode.SYP_OLD));
        Assert.Equal(500m, book.Balance(CurrencyCode.SYP));
        Assert.Equal(F.SypOld(150), ConversionCalculator.Redenominate(F.Syp(1.5m), CurrencyCode.SYP_OLD, CurrencyRegistry.Default));
    }

    [Fact]
    public void Market_conversion_cannot_involve_old_syp_and_needs_a_rate()
    {
        var book = new Book();
        F.Throws("CONV.MarketWithOldSyp", () => book.Convert(F.SypOld(100), CurrencyCode.USD, EntryDirection.Debit, F.Rate(F.UsdSyp, 1)));
        F.Throws("CONV.RateRequired", () => book.Convert(F.Try(100), CurrencyCode.USD, EntryDirection.Debit, null));
        F.Throws("C04.UnspecifiedSyp", () => book.Convert(new Money(1, CurrencyCode.SYP_UNSPECIFIED), CurrencyCode.SYP, EntryDirection.Debit,
            null, ConversionKind.Redenomination));
    }

    [Fact]
    public void INV_L05_LegsOppositeDirectionsDifferentCurrencies_PostedAndReversedTogether()
    {
        var book = new Book();
        var conversion = book.Convert(F.Usd(100), CurrencyCode.TRY, EntryDirection.Debit, F.Rate(F.UsdTry, 34.10m), post: false);
        Assert.NotEqual(conversion.SourceLeg.Direction, conversion.TargetLeg.Direction);
        Assert.NotEqual(conversion.SourceLeg.Amount.Currency, conversion.TargetLeg.Amount.Currency);
        Assert.All(conversion.Legs, l => Assert.Equal(conversion.Id, l.ConversionId));

        // A leg cannot be posted or reversed alone.
        F.Throws("L05.PostThroughConversion", () => conversion.SourceLeg.Post(F.Accountant, F.Now, F.Today, book.All));
        Assert.All(conversion.Legs, l => Assert.True(l.IsDraft));

        book.PostConversion(conversion);
        Assert.All(conversion.Legs, l => Assert.Equal(TransactionStatus.Posted, l.Status));
        F.Throws("L05.ReverseThroughConversion", () => book.Reverse(conversion.TargetLeg));

        var reversals = conversion.Reverse("سعر خاطئ", F.Accountant, F.Now, F.Today);
        book.All.AddRange(reversals);
        Assert.Equal(2, reversals.Count);
        Assert.All(conversion.Legs, l => Assert.Equal(TransactionStatus.Reversed, l.Status));
        Assert.Equal(TransactionStatus.Reversed, conversion.Status);
        Assert.Equal(0m, book.Balance(CurrencyCode.USD));
        Assert.Equal(0m, book.Balance(CurrencyCode.TRY));
        F.Throws("L04.AlreadyReversed", () => conversion.Reverse("مرة ثانية", F.Accountant, F.Now, F.Today));
    }

    [Fact]
    public void L05_if_one_leg_cannot_post_neither_is_posted()
    {
        var book = new Book();
        book.Post(TransactionType.OpeningBalance, F.Try(10), F.Today, EntryDirection.Debit);
        var conversion = CurrencyConversion.Create(book.Merchant.Id,
            new NewConversion(book.Party, F.Usd(1), CurrencyCode.TRY, ConversionKind.Market, EntryDirection.Debit, F.Day(1), F.Key(),
                F.Rate(F.UsdTry, 34m)),
            CurrencyRegistry.Default, F.Accountant, F.Now);

        F.Throws("L09.TransactionBeforeOpeningBalance", () => book.PostConversion(conversion));
        Assert.All(conversion.Legs, l => Assert.True(l.IsDraft));
        Assert.Equal(TransactionStatus.Draft, conversion.Status);
    }

    [Fact]
    public void Payment_linked_to_a_conversion_is_reversed_only_after_the_conversion()
    {
        var book = new Book();
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        var conversion = book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), payment: payment);

        F.Throws("L05.ReverseConversionFirst", () => book.Reverse(payment, conversions: [conversion]));
        book.All.AddRange(conversion.Reverse("خطأ", F.Accountant, F.Now, F.Today));
        book.Reverse(payment, conversions: [conversion]);
        Assert.Equal(0m, book.Balance(CurrencyCode.TRY));
        Assert.Equal(0m, book.Balance(CurrencyCode.USD));
    }

    [Fact]
    public void Related_payment_must_match_currency_direction_amount_and_be_posted()
    {
        var book = new Book();
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(1_000));
        var rate = F.Rate(F.UsdTry, 34m);
        F.Throws("CONV.ExceedsPayment", () => book.Convert(F.Try(1_001), CurrencyCode.USD, EntryDirection.Credit, rate, payment: payment));
        F.Throws("CONV.DirectionMismatchPayment", () => book.Convert(F.Try(1_000), CurrencyCode.USD, EntryDirection.Debit, rate, payment: payment));
        F.Throws("CONV.PaymentCurrency", () => book.Convert(F.Usd(10), CurrencyCode.TRY, EntryDirection.Credit, rate, payment: payment));
        var sale = book.Post(TransactionType.CreditSale, F.Try(5));
        F.Throws("CONV.RelatedNotPayment", () => book.Convert(F.Try(5), CurrencyCode.USD, EntryDirection.Debit, rate, payment: sale));
        var draftPayment = book.Draft(TransactionType.PaymentReceived, F.Try(5));
        F.Throws("CONV.PaymentNotPosted", () => book.Convert(F.Try(5), CurrencyCode.USD, EntryDirection.Credit, rate, payment: draftPayment));
        var other = new Book("سامر");
        F.Throws("L01.PartyOfOtherMerchant", () => CurrencyConversion.Create(book.Merchant.Id,
            new NewConversion(other.Party, F.Try(5), CurrencyCode.USD, ConversionKind.Market, EntryDirection.Credit, F.Today, F.Key(), rate),
            CurrencyRegistry.Default, F.Accountant, F.Now));
    }

    [Theory]
    [InlineData(3_410, CurrencyCode.TRY, CurrencyCode.USD, 34.10, 100.00)]   // quote → base: divide
    [InlineData(100, CurrencyCode.USD, CurrencyCode.TRY, 34.10, 3_410.00)]   // base → quote: multiply
    [InlineData(1_000, CurrencyCode.TRY, CurrencyCode.USD, 34.10, 29.33)]    // 29.3255… → 29.33
    [InlineData(0.15, CurrencyCode.USD, CurrencyCode.TRY, 34.10, 5.12)]      // 5.115 → 5.12 (AwayFromZero)
    public void INV_L06_TargetEqualsRoundedSourceTimesOrDividedByRate(decimal source, CurrencyCode from, CurrencyCode to, decimal rate, decimal expected)
    {
        var target = ConversionCalculator.Convert(new Money(source, from), to, F.Rate(F.UsdTry, rate), CurrencyRegistry.Default);
        Assert.Equal(new Money(expected, to), target);
    }

    [Fact]
    public void L06_rejects_rate_for_another_pair_and_target_rounding_to_zero()
    {
        F.Throws("L06.PairMismatch", () => ConversionCalculator.Convert(F.Try(1), CurrencyCode.SYP, F.Rate(F.UsdTry, 34m), CurrencyRegistry.Default));
        F.Throws("CONV.TargetRoundsToZero", () => new Book().Convert(F.Try(0.1m), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34m)));
    }

    [Fact]
    public void Rounding_difference_stays_visible_in_the_conversion_legs()
    {
        var book = new Book();
        var conversion = book.Convert(F.Try(1_000), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m));
        Assert.Equal(F.Try(1_000), conversion.SourceLeg.Amount);
        Assert.Equal(F.Usd(29.33m), conversion.TargetLeg.Amount);
    }
}
