using Platform.Application;
using Platform.Domain.SharedKernel;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Services;

namespace Platform.Application.Tests;

internal sealed class FixedClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    public BusinessDate Today => new(DateOnly.FromDateTime(Now.UtcDateTime));
}

/// <summary>All use cases over one store (memory, or PostgreSQL in CI), as the API wires them.</summary>
internal sealed class TestApp
{
    public FixedClock Clock { get; } = new();
    public IPlatformStore Store { get; } = TestDatabase.CreateStore();
    public InMemoryFileStorage Files { get; } = new();
    public PlatformOptions Options { get; } = new(CurrencyRegistry.Default);
    public UserId Admin { get; } = new(Guid.CreateVersion7());

    public AuthService Auth => new(Store, new IdentityPasswordHasher(), Clock);
    public MerchantsService Merchants => new(Store, Clock, Options);
    public RatesService Rates => new(Store, Clock);
    public LedgerService Ledger => new(Store, Clock, Options);
    public ConversionsService Conversions => new(Store, Clock, Options);
    public DocumentsService Documents => new(Store, Files, Clock, Options);
    public StatementsService Statements => new(Store, Files, new StatementExcelWriter(), Clock, Options);
    public AuditService Audit => new(Store);

    public async Task<(MerchantId Merchant, PartyId Party)> MerchantWithPartyAsync(string party = "أحمد", string? ratePolicy = null)
    {
        var m = await Merchants.CreateAsync(new CreateMerchantRequest("محل الأمانة", null), Admin);
        var p = await Merchants.CreatePartyAsync(new MerchantId(m.Id), new CreatePartyRequest(party, true, false, ratePolicy, null, ["ابو محمد"]), Admin);
        return (new MerchantId(m.Id), new PartyId(p.Id));
    }

    /// <summary>Signed balance as the accountant reads it: positive = on the party, negative = for the party, zero balances are not listed.</summary>
    public async Task<string> BalanceAsync(MerchantId m, string currency)
    {
        var b = (await Merchants.ListPartiesAsync(m, null)).Single().Balances.SingleOrDefault(x => x.Currency == currency);
        return b is null ? "0" : (b.Side == "ForParty" ? "-" : "") + b.Balance;
    }

    public Task<TransactionView> PostAsync(MerchantId m, PartyId p, string type, string amount, string currency, string date = "2026-12-01",
        string? direction = null, string? key = null) =>
        Ledger.CreateAsync(m, new CreateTransactionRequest(p.Value, type, direction, amount, currency, date, null, null, null, true), key, Admin);

    public async Task QuotesAsync()
    {
        Clock.Now = Clock.Now.AddMinutes(1);
        await Rates.EnterAsync(new EnterQuoteRequest("USD", "TRY", "34.00", "34.20", null), Admin);
        await Rates.EnterAsync(new EnterQuoteRequest("USD", "SYP", "13000", "13100", null), Admin);
        Clock.Now = Clock.Now.AddMinutes(1);
    }

    public static string Code(Exception e) => e switch
    {
        DomainException d => d.Error.Code,
        AuthenticationFailedException a => a.Code,
        NotFoundException => "NOT_FOUND",
        _ => e.GetType().Name,
    };

    public static async Task<string> FailsAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { return Code(e); }
        throw new Xunit.Sdk.XunitException("Expected the action to fail.");
    }
}
