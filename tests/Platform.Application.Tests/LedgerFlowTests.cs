using Platform.Domain.SharedKernel;

namespace Platform.Application.Tests;

public sealed class LedgerFlowTests
{
    private static string Balance(PartySummaryView p, string currency) => p.Balances.Single(b => b.Currency == currency).Balance;

    [Fact]
    public async Task Balances_are_kept_per_currency_and_never_summed()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "CreditSale", "500", "USD");
        await app.PostAsync(m, p, "CreditSale", "10000", "TRY");
        await app.PostAsync(m, p, "PaymentReceived", "200", "USD");

        var party = (await app.Merchants.ListPartiesAsync(m, null)).Single();
        Assert.Equal("300.00", Balance(party, "USD"));
        Assert.Equal("10000.00", Balance(party, "TRY"));
        Assert.Equal(2, party.Balances.Count);
    }

    [Fact]
    public async Task Search_finds_party_by_alias()
    {
        var app = new TestApp();
        var (m, _) = await app.MerchantWithPartyAsync();
        Assert.Single(await app.Merchants.ListPartiesAsync(m, "ابو محمد"));
        Assert.Empty(await app.Merchants.ListPartiesAsync(m, "سامر"));
    }

    [Fact]
    public async Task Same_idempotency_key_returns_the_same_transaction()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var first = await app.PostAsync(m, p, "CreditSale", "100", "USD", key: "k-1");
        var again = await app.PostAsync(m, p, "CreditSale", "100", "USD", key: "k-1");
        Assert.Equal(first.Id, again.Id);
        Assert.Single((await app.Ledger.GetPartyAsync(m, p)).Transactions);
    }

    [Fact]
    public async Task Same_key_with_different_content_is_refused()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "CreditSale", "100", "USD", key: "k-1");
        var code = await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "999", "USD", key: "k-1"));
        Assert.StartsWith("L08", code);
    }

    [Fact]
    public async Task Posted_transactions_are_reversed_not_edited()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var tx = await app.PostAsync(m, p, "CreditSale", "100", "USD");

        var edit = await TestApp.FailsAsync(() => app.Ledger.UpdateAsync(m, new(tx.Id),
            new UpdateTransactionRequest(null, "50", "USD", "2026-12-01", null, null), app.Admin));
        Assert.StartsWith("L03", edit);

        var result = await app.Ledger.ReverseAsync(m, new(tx.Id), new ReverseRequest("خطأ إدخال"), app.Admin);
        Assert.Equal("Reversed", result.Original.Status);
        Assert.Equal(tx.Id, Assert.Single(result.Reversals).ReversalOfId);

        Assert.Equal("0", await app.BalanceAsync(m, "USD"));

        Assert.StartsWith("L04", await TestApp.FailsAsync(() => app.Ledger.ReverseAsync(m, new(tx.Id), new ReverseRequest("مرة ثانية"), app.Admin)));
    }

    [Fact]
    public async Task Drafts_can_be_edited_deleted_and_posted()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var draft = await app.Ledger.CreateAsync(m, new CreateTransactionRequest(p.Value, "CreditSale", null, "100", "USD", "2026-12-01", "مسودة", null, null, false), null, app.Admin);
        Assert.Equal("Draft", draft.Status);
        var edited = await app.Ledger.UpdateAsync(m, new(draft.Id), new UpdateTransactionRequest(null, "120", "USD", "2026-12-02", "معدلة", null), app.Admin);
        Assert.Equal("120.00", edited.Amount);
        var posted = await app.Ledger.PostAsync(m, new(draft.Id), app.Admin);
        Assert.Equal("Posted", posted.Status);

        var other = await app.Ledger.CreateAsync(m, new CreateTransactionRequest(p.Value, "CreditSale", null, "5", "USD", "2026-12-01", null, null, null, false), null, app.Admin);
        await app.Ledger.DeleteAsync(m, new(other.Id), app.Admin);
        Assert.Single((await app.Ledger.GetPartyAsync(m, p)).Transactions);
    }

    [Fact]
    public async Task One_opening_balance_per_currency()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "OpeningBalance", "1000", "USD", direction: "Debit");
        Assert.StartsWith("L09", await TestApp.FailsAsync(() => app.PostAsync(m, p, "OpeningBalance", "5", "USD", direction: "Debit")));
        await app.PostAsync(m, p, "OpeningBalance", "5", "TRY", direction: "Credit");
    }

    [Fact]
    public async Task Merchants_cannot_see_each_others_parties()
    {
        var app = new TestApp();
        var (m1, p1) = await app.MerchantWithPartyAsync();
        var (m2, _) = await app.MerchantWithPartyAsync("سامر");
        Assert.Equal("NOT_FOUND", await TestApp.FailsAsync(() => app.Ledger.GetPartyAsync(m2, p1)));
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.PostAsync(m2, p1, "CreditSale", "1", "USD")));
        _ = m1;
    }

    [Fact]
    public async Task Bad_input_is_rejected_with_input_code()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        Assert.Equal("INPUT.Invalid", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "abc", "USD")));
        Assert.Equal("INPUT.Invalid", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "1", "EUR")));
        Assert.Equal("INPUT.Invalid", await TestApp.FailsAsync(() => app.PostAsync(m, p, "1", "1", "USD")));
        Assert.Equal("INPUT.Invalid", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "1", "USD", date: "10/12/2026")));
    }

    [Fact]
    public async Task Negative_and_unpostable_amounts_are_refused()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "-5", "USD")));
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "5", "SYP_UNSPECIFIED")));
        Assert.NotEqual("", await TestApp.FailsAsync(() => app.PostAsync(m, p, "CreditSale", "5.123", "USD")));
    }

    [Fact]
    public async Task Balances_report_has_running_balance_and_period()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "CreditSale", "100", "USD", date: "2026-11-01");
        await app.PostAsync(m, p, "CreditSale", "50", "USD", date: "2026-12-02");
        await app.PostAsync(m, p, "PaymentReceived", "30", "USD", date: "2026-12-03");

        var report = await app.Ledger.BalancesAsync(m, p, "2026-12-01", "2026-12-31");
        var usd = report.Currencies.Single();
        Assert.Equal("100.00", usd.Opening);
        Assert.Equal("120.00", usd.Closing);
        Assert.Equal(["150.00", "120.00"], usd.Movements.Select(x => x.RunningBalance));
        Assert.Equal("OnParty", usd.Side);
    }

    [Fact]
    public async Task Every_change_writes_an_audit_event()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        var tx = await app.PostAsync(m, p, "CreditSale", "100", "USD");
        var events = await app.Audit.ListAsync(m.Value, null, 50);
        Assert.Contains(events, e => e.EventType == "MerchantCreated");
        Assert.Contains(events, e => e.EventType == "PartyCreated");
        Assert.Contains(events, e => e.EventType == "TransactionPosted" && e.AggregateId == tx.Id && e.Actor == app.Admin.Value);
    }

    [Fact]
    public async Task Failed_use_case_leaves_no_trace()
    {
        var app = new TestApp();
        var (m, p) = await app.MerchantWithPartyAsync();
        await app.PostAsync(m, p, "OpeningBalance", "1", "USD", direction: "Debit");
        var before = (await app.Audit.ListAsync(m.Value, null, 100)).Count;
        await TestApp.FailsAsync(() => app.PostAsync(m, p, "OpeningBalance", "2", "USD", direction: "Debit"));
        Assert.Equal(before, (await app.Audit.ListAsync(m.Value, null, 100)).Count);
    }
}
