using Platform.Domain.Currency;
using Platform.Domain.Ledger;
using Platform.Domain.SharedKernel;
using Platform.Domain.Statements;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Tests;

public class BalanceCalculatorTests
{
    [Fact]
    public void Period_report_has_opening_movements_and_closing_per_currency()
    {
        var book = new Book();
        book.Post(TransactionType.OpeningBalance, F.Usd(200), F.Day(1, 11), EntryDirection.Debit);
        book.Post(TransactionType.CreditSale, F.Usd(50), F.Day(15, 11));
        book.Post(TransactionType.PaymentReceived, F.Usd(30), F.Day(2));
        book.Post(TransactionType.CreditPurchase, F.Try(1_000), F.Day(3));
        book.Post(TransactionType.CreditSale, F.Usd(5), F.Day(11));          // after period end

        var report = BalanceCalculator.Calculate(book.Party.Id, book.All, F.Day(1), F.Day(10));

        var usd = report.For(CurrencyCode.USD)!;
        Assert.Equal(250m, usd.Opening.Value);
        Assert.Equal(220m, usd.Closing.Value);
        Assert.Equal(220m, Assert.Single(usd.Movements).RunningBalance.Value);
        var @try = report.For(CurrencyCode.TRY)!;
        Assert.Equal(0m, @try.Opening.Value);
        Assert.Equal(-1_000m, @try.Closing.Value);
    }

    [Fact]
    public void Period_bounds_are_inclusive_and_reversal_pair_nets_to_zero()
    {
        var book = new Book();
        var sale = book.Post(TransactionType.CreditSale, F.Usd(40), F.Day(1));
        book.Post(TransactionType.CreditSale, F.Usd(60), F.Day(10));
        book.Reverse(sale);

        var report = BalanceCalculator.Calculate(book.Party.Id, book.All, F.Day(1), F.Day(10));
        var usd = report.For(CurrencyCode.USD)!;
        Assert.Equal(3, usd.Movements.Count);
        Assert.Equal(60m, usd.Closing.Value);
        F.Throws("BAL.InvalidPeriod", () => BalanceCalculator.Calculate(book.Party.Id, book.All, F.Day(10), F.Day(1)));
    }
}

public class StatementTests
{
    private static GeneratedStatement Generate(Book book, StatementDisplayMode mode = StatementDisplayMode.PerCurrency,
        ConsolidationRequest? consolidation = null) =>
        GeneratedStatement.Generate(book.Merchant.Id, book.Party, F.Day(1), F.Day(31), mode, book.All, consolidation,
            CurrencyRegistry.Default, F.Accountant, F.Now);

    [Fact]
    public void Statement_is_a_frozen_snapshot_and_detects_staleness()
    {
        var book = new Book();
        var sale = book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(2));
        var statement = Generate(book);
        Assert.False(statement.IsStale(book.All));

        book.Reverse(sale);

        var section = Assert.Single(statement.Snapshot.Sections);
        Assert.Equal(100m, section.ClosingBalance);   // what was sent stays as it was
        Assert.Single(section.Lines);
        Assert.True(statement.IsStale(book.All));
        Assert.Contains(statement.DomainEvents, e => e is StatementGenerated);
    }

    [Fact]
    public void Statement_shows_payment_and_conversion_line_with_rate()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(1));
        var payment = book.Post(TransactionType.PaymentReceived, F.Try(3_410));
        book.Convert(F.Try(3_410), CurrencyCode.USD, EntryDirection.Credit, F.Rate(F.UsdTry, 34.10m), payment: payment);

        var statement = Generate(book);
        var usd = statement.Snapshot.Sections.Single(s => s.Currency == CurrencyCode.USD);
        var @try = statement.Snapshot.Sections.Single(s => s.Currency == CurrencyCode.TRY);
        Assert.Equal(0m, usd.ClosingBalance);
        Assert.Equal(0m, @try.ClosingBalance);
        Assert.Contains(usd.Lines, l => l.Type == TransactionType.ConversionLeg && l.Description!.Contains("بسعر 34.10"));
        Assert.Contains(@try.Lines, l => l.Type == TransactionType.PaymentReceived && l.Credit == 3_410m);
    }

    [Fact]
    public void Consolidated_view_is_display_only_with_rate_and_disclaimer()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(100), F.Day(1));
        book.Post(TransactionType.CreditPurchase, F.Try(341), F.Day(2));
        book.Post(TransactionType.CreditSale, F.SypOld(1_200_000), F.Day(3));
        var countBefore = book.All.Count;
        var rates = new Dictionary<CurrencyCode, RateSnapshot>
        {
            [CurrencyCode.TRY] = F.Rate(F.UsdTry, 34.10m),
            [CurrencyCode.SYP] = F.Rate(F.UsdSyp, 12_000m),
        };

        var statement = Generate(book, StatementDisplayMode.Consolidated, new ConsolidationRequest(CurrencyCode.USD, rates));

        var consolidated = statement.Snapshot.Consolidated!;
        Assert.Equal(GeneratedStatement.ConsolidationDisclaimer, consolidated.Disclaimer);
        Assert.Equal(100m - 10m + 1m, consolidated.Total);     // 341 TRY = 10 USD owed to party; 1.2M old = 12,000 SYP = 1 USD
        Assert.Equal(3, statement.Snapshot.Sections.Count);    // original balances stay per currency
        Assert.Contains(consolidated.Lines, l => l.Currency == CurrencyCode.TRY && l.Rate!.AppliedRate == 34.10m && l.OriginalBalance == -341m);
        Assert.Equal(countBefore, book.All.Count);             // no transaction written
    }

    [Fact]
    public void Consolidation_requires_rates_and_matching_mode()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Try(10), F.Day(1));
        F.Throws("STMT.ConsolidationRequired", () => Generate(book, StatementDisplayMode.Consolidated));
        F.Throws("STMT.ConsolidationNotAllowed", () => Generate(book, StatementDisplayMode.PerCurrency,
            new ConsolidationRequest(CurrencyCode.USD, new Dictionary<CurrencyCode, RateSnapshot>())));
        F.Throws("STMT.RateMissing", () => Generate(book, StatementDisplayMode.Consolidated,
            new ConsolidationRequest(CurrencyCode.USD, new Dictionary<CurrencyCode, RateSnapshot>())));
    }

    [Fact]
    public void Statement_lifecycle_generated_exported_delivered()
    {
        var book = new Book();
        book.Post(TransactionType.CreditSale, F.Usd(1), F.Day(1));
        var statement = Generate(book);
        F.Throws("STMT.InvalidTransition", () => statement.MarkDelivered(F.Now));
        F.Throws("STMT.NoFiles", () => statement.MarkExported(null, null));
        statement.MarkExported("statements/1.pdf", null);
        statement.MarkDelivered(F.Now);
        Assert.Equal(StatementStatus.Delivered, statement.Status);
        Assert.Contains(statement.DomainEvents, e => e is StatementDelivered);
        statement.MarkSuperseded();
        F.Throws("STMT.InvalidTransition", statement.MarkSuperseded);
    }

    [Fact]
    public void Display_mode_default_comes_from_party_then_merchant()
    {
        var book = new Book();
        Assert.Equal(StatementDisplayMode.PerCurrency, book.Party.EffectiveStatementDisplayMode(book.Merchant.Settings));
        book.Merchant.ChangeSettings(book.Merchant.Settings with { DefaultStatementDisplayMode = StatementDisplayMode.Consolidated });
        Assert.Equal(StatementDisplayMode.Consolidated, book.Party.EffectiveStatementDisplayMode(book.Merchant.Settings));
        book.Party.ChangeStatementDisplayMode(StatementDisplayMode.PerCurrency);
        Assert.Equal(StatementDisplayMode.PerCurrency, book.Party.EffectiveStatementDisplayMode(book.Merchant.Settings));
    }
}
