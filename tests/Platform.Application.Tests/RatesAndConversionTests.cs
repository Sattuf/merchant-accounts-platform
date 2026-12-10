namespace Platform.Application.Tests;

public sealed class RatesAndConversionTests
{
    [Fact]
    public async Task Latest_rates_include_derived_cross_rate()
    {
        var app = new TestApp();
        await app.QuotesAsync();
        var latest = await app.Rates.LatestAsync();
        Assert.Contains(latest, q => q.Pair == "USD/TRY" && !q.IsDerived);
        Assert.Contains(latest, q => q.Pair == "USD/SYP" && !q.IsDerived);
        Assert.Contains(latest, q => q.Pair == "TRY/SYP" && q.IsDerived);
    }

    [Fact]
    public async Task Superseding_a_quote_keeps_history()
    {
        var app = new TestApp();
        var q = await app.Rates.EnterAsync(new EnterQuoteRequest("USD", "TRY", "34", "34.2", null), app.Admin);
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        var next = await app.Rates.SupersedeAsync(new(q.Id), new SupersedeQuoteRequest("34.5", "34.7", null), app.Admin);
        var history = await app.Rates.HistoryAsync("USD/TRY", 10);
        Assert.Equal(2, history.Count);
        Assert.Equal(next.Id, history.Single(h => h.Id == q.Id).SupersededBy);
    }

    [Fact]
    public async Task Invalid_quotes_are_refused()
    {
        var app = new TestApp();
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Rates.EnterAsync(new EnterQuoteRequest("USD", "TRY", "35", "34", null), app.Admin)));
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Rates.EnterAsync(new EnterQuoteRequest("TRY", "USD", "1", "1", null), app.Admin)));
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Rates.EnterAsync(new EnterQuoteRequest("USD", "TRY", "34", "34.2", app.Clock.Now.AddDays(1)), app.Admin)));
    }

    [Fact]
    public async Task Payment_in_another_currency_settles_debt_through_a_conversion()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync(ratePolicy: "ByDirection");   // receiving from the party → Sell (34.20)
        await app.QuotesAsync();
        await app.PostAsync(m, p, "CreditSale", "1000", "USD");
        var payment = await app.PostAsync(m, p, "PaymentReceived", "3420", "TRY");

        var request = new ConversionRequest(p.Value, null, null, "USD", null, null, payment.Id, null, null);
        var preview = await app.Conversions.PreviewAsync(m, request);
        Assert.Equal("100.00", preview.TargetAmount);

        var result = await app.Conversions.CreateAsync(m, request, null, app.Admin);
        Assert.Equal(2, result.Legs.Count);
        Assert.All(result.Legs, l => Assert.Equal("Posted", l.Status));

        Assert.Equal("900.00", await app.BalanceAsync(m, "USD"));
        Assert.Equal("0", await app.BalanceAsync(m, "TRY"));

        Assert.Equal("CONV.PaymentAlreadySettled", await TestApp.FailsAsync(() => app.Conversions.CreateAsync(m, request, null, app.Admin)));
    }

    [Fact]
    public async Task Conversion_reversal_restores_both_currencies()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.QuotesAsync();
        await app.PostAsync(m, p, "CreditSale", "1000", "USD");
        var payment = await app.PostAsync(m, p, "PaymentReceived", "3420", "TRY");
        var conv = await app.Conversions.CreateAsync(m, new ConversionRequest(p.Value, null, null, "USD", null, null, payment.Id, null, null), null, app.Admin);

        var reversed = await app.Conversions.ReverseAsync(m, new(conv.Conversion.Id), new ReverseRequest("خطأ"), app.Admin);
        Assert.Equal("Reversed", reversed.Conversion.Status);
        Assert.Equal("1000.00", await app.BalanceAsync(m, "USD"));
        Assert.Equal("-3420.00", await app.BalanceAsync(m, "TRY"));
    }

    [Fact]
    public async Task Redenomination_needs_no_rate()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "CreditSale", "500000", "SYP_OLD");
        var result = await app.Conversions.CreateAsync(m, new ConversionRequest(p.Value, "500000", "SYP_OLD", "SYP", null, "Debit", null, null, null), null, app.Admin);
        Assert.Equal("Redenomination", result.Conversion.Kind);
        Assert.Null(result.Conversion.Rate);
        Assert.Equal("0", await app.BalanceAsync(m, "SYP_OLD"));
        Assert.Equal("5000.00", await app.BalanceAsync(m, "SYP"));
    }

    [Fact]
    public async Task Default_policy_is_mid_rate()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.QuotesAsync();
        var payment = await app.PostAsync(m, p, "PaymentReceived", "3410", "TRY");
        var preview = await app.Conversions.PreviewAsync(m, new ConversionRequest(p.Value, null, null, "USD", null, null, payment.Id, null, null));
        Assert.Equal("Mid", preview.EffectivePolicy);
        Assert.Equal("100.00", preview.TargetAmount);   // 3410 / 34.10
    }

    [Fact]
    public async Task Market_conversion_without_quotes_needs_manual_rate()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var payment = await app.PostAsync(m, p, "PaymentReceived", "3410", "TRY");
        var request = new ConversionRequest(p.Value, null, null, "USD", null, null, payment.Id, null, null);
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.Conversions.CreateAsync(m, request, null, app.Admin)));
        var result = await app.Conversions.CreateAsync(m, request with { ManualRate = "34.10" }, null, app.Admin);
        Assert.Equal("100.00", result.Conversion.TargetAmount);
        Assert.True(result.Conversion.Rate!.IsOverride);
    }
}
