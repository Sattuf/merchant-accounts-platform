using Platform.Domain.Currency;
using Platform.Domain.Ledger;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Tests;

internal static class F
{
    public static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    public static readonly BusinessDate Today = BusinessDate.Of(2026, 12, 10);
    public static readonly UserId Accountant = UserId.New();
    public static readonly CurrencyPair UsdTry = new(CurrencyCode.USD, CurrencyCode.TRY);
    public static readonly CurrencyPair UsdSyp = new(CurrencyCode.USD, CurrencyCode.SYP);

    public static Money Usd(decimal amount) => new(amount, CurrencyCode.USD);
    public static Money Try(decimal amount) => new(amount, CurrencyCode.TRY);
    public static Money Syp(decimal amount) => new(amount, CurrencyCode.SYP);
    public static Money SypOld(decimal amount) => new(amount, CurrencyCode.SYP_OLD);

    public static IdempotencyKey Key() => new(Guid.NewGuid().ToString("N"));

    public static BusinessDate Day(int day, int month = 12, int year = 2026) => BusinessDate.Of(year, month, day);

    public static Merchant Merchant(string name = "متجر الأمل") => Tenancy.Merchant.Create(name, Accountant, Now);

    public static Party Party(Merchant merchant, string name = "أحمد") =>
        Parties.Party.Create(merchant.Id, name, PartyRole.Customer, Now);

    public static RateSnapshot Rate(CurrencyPair pair, decimal rate) => RateSnapshot.Override(pair, rate, RatePolicy.Manual, Now);

    public static DomainException Throws(string expectedCode, Action action)
    {
        var ex = Assert.Throws<DomainException>(action);
        Assert.Equal(expectedCode, ex.Code);
        return ex;
    }
}

/// <summary>One merchant, one party and its transaction history, to keep ledger tests short.</summary>
internal sealed class Book
{
    public Merchant Merchant { get; } = F.Merchant();
    public Party Party { get; }
    public List<AccountTransaction> All { get; } = [];
    public List<CurrencyConversion> Conversions { get; } = [];

    public Book(string partyName = "أحمد") => Party = F.Party(Merchant, partyName);

    public AccountTransaction Draft(TransactionType type, Money amount, BusinessDate? date = null, EntryDirection? direction = null,
        string? description = null, ExtractedEntryId? source = null, IdempotencyKey? key = null) =>
        AccountTransaction.CreateDraft(Merchant.Id,
            new NewTransaction(Party, type, direction, amount, date ?? F.Today, key ?? F.Key(), description, SourceExtractedEntryId: source),
            F.Accountant, F.Now);

    public AccountTransaction Post(TransactionType type, Money amount, BusinessDate? date = null, EntryDirection? direction = null,
        string? description = null)
    {
        var tx = Draft(type, amount, date, direction, description);
        PostExisting(tx);
        return tx;
    }

    public void PostExisting(AccountTransaction tx)
    {
        tx.Post(F.Accountant, F.Now, F.Today, All);
        All.Add(tx);
    }

    public AccountTransaction Reverse(AccountTransaction tx, string reason = "خطأ إدخال", IReadOnlyCollection<CurrencyConversion>? conversions = null)
    {
        var reversal = tx.Reverse(reason, F.Accountant, F.Now, F.Today, conversions ?? []);
        All.Add(reversal);
        return reversal;
    }

    public CurrencyConversion Convert(Money source, CurrencyCode target, EntryDirection targetLegDirection, RateSnapshot? rate,
        ConversionKind kind = ConversionKind.Market, AccountTransaction? payment = null, bool post = true)
    {
        var conversion = CurrencyConversion.Create(Merchant.Id,
            new NewConversion(Party, source, target, kind, targetLegDirection, F.Today, F.Key(), rate, payment),
            CurrencyRegistry.Default, F.Accountant, F.Now);
        if (post) PostConversion(conversion);
        return conversion;
    }

    public void PostConversion(CurrencyConversion conversion)
    {
        conversion.Post(F.Accountant, F.Now, F.Today, All, Conversions);
        All.AddRange(conversion.Legs);
        Conversions.Add(conversion);
    }

    public decimal Balance(CurrencyCode currency) => BalanceCalculator.BalanceOf(Party.Id, currency, All, F.Today).Value;
}
