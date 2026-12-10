using System.Globalization;

namespace Platform.Domain.SharedKernel;

/// <summary>Closed set of currencies (D3). SYP is the new Syrian pound; SYP_OLD the old one (100 old = 1 new).
/// SYP_UNSPECIFIED exists only for extraction drafts and can never be posted (C04).</summary>
public enum CurrencyCode
{
    USD = 1,
    TRY = 2,
    SYP = 3,
    SYP_OLD = 4,
    SYP_UNSPECIFIED = 5,
}

public sealed record CurrencyInfo(CurrencyCode Code, int Decimals, bool IsPostable, string Symbol);

/// <summary>Per-currency decimals and postability. The only place that knows how many decimals a currency has.</summary>
public sealed class CurrencyRegistry
{
    public const int MaxAmountScale = 4;   // numeric(19,4)
    public const int MaxRateScale = 8;     // numeric(20,8)

    private readonly Dictionary<CurrencyCode, CurrencyInfo> _currencies;

    /// <param name="newSypDecimals">Decimals of the new Syrian pound (open question; default 2).</param>
    public CurrencyRegistry(int newSypDecimals = 2)
    {
        Guard.Against(newSypDecimals is < 0 or > MaxAmountScale, "CUR.InvalidDecimals", "SYP decimals must be between 0 and 4.");
        _currencies = new()
        {
            [CurrencyCode.USD] = new(CurrencyCode.USD, 2, true, "$"),
            [CurrencyCode.TRY] = new(CurrencyCode.TRY, 2, true, "ل.ت"),
            [CurrencyCode.SYP] = new(CurrencyCode.SYP, newSypDecimals, true, "ل.س"),
            [CurrencyCode.SYP_OLD] = new(CurrencyCode.SYP_OLD, 0, true, "ل.س.ق"),
            [CurrencyCode.SYP_UNSPECIFIED] = new(CurrencyCode.SYP_UNSPECIFIED, MaxAmountScale, false, "ل.س؟"),
        };
    }

    public static CurrencyRegistry Default { get; } = new();

    public CurrencyInfo this[CurrencyCode code] =>
        _currencies.TryGetValue(code, out var info)
            ? info
            : throw new DomainException(new("CUR.Unknown", $"Unknown currency {(int)code}."));

    public int Decimals(CurrencyCode code) => this[code].Decimals;

    public bool IsPostable(CurrencyCode code) => this[code].IsPostable;

    /// <summary>The single rounding rule of the system: AwayFromZero on the target currency's decimals.</summary>
    public decimal Round(decimal value, CurrencyCode code) =>
        decimal.Round(value, Decimals(code), MidpointRounding.AwayFromZero);

    public string Format(decimal amount, CurrencyCode code) =>
        amount.ToString("N" + Decimals(code), CultureInfo.InvariantCulture);
}

/// <summary>A non-negative amount in one currency. Direction is carried separately by <see cref="EntryDirection"/>.</summary>
public readonly record struct Money
{
    public const decimal MaxAmount = 999_999_999_999_999m; // fits numeric(19,4)

    public decimal Amount { get; }
    public CurrencyCode Currency { get; }

    public Money(decimal amount, CurrencyCode currency)
    {
        Guard.Against(!Enum.IsDefined(currency), "CUR.Unknown", $"Unknown currency {(int)currency}.");
        Guard.Against(amount < 0, "C02.NegativeAmount", "Money cannot be negative; use EntryDirection for sign.");
        Guard.Against(amount > MaxAmount, "MONEY.TooLarge", "Amount exceeds the supported range.");
        Guard.Against(!Guard.FitsScale(amount, CurrencyRegistry.MaxAmountScale), "MONEY.TooPrecise",
            $"Amount supports at most {CurrencyRegistry.MaxAmountScale} decimals.");
        Amount = amount;
        Currency = currency;
    }

    public static Money Zero(CurrencyCode currency) => new(0m, currency);

    public bool IsZero => Amount == 0m;

    public Money Add(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(Amount + other.Amount, Currency);
    }

    public Money Subtract(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(Amount - other.Amount, Currency);
    }

    public int CompareTo(Money other)
    {
        EnsureSameCurrency(other);
        return Amount.CompareTo(other.Amount);
    }

    public static Money operator +(Money a, Money b) => a.Add(b);
    public static Money operator -(Money a, Money b) => a.Subtract(b);
    public static bool operator >(Money a, Money b) => a.CompareTo(b) > 0;
    public static bool operator <(Money a, Money b) => a.CompareTo(b) < 0;
    public static bool operator >=(Money a, Money b) => a.CompareTo(b) >= 0;
    public static bool operator <=(Money a, Money b) => a.CompareTo(b) <= 0;

    private void EnsureSameCurrency(Money other) =>
        Guard.Against(other.Currency != Currency, "C01.CurrencyMismatch",
            $"Cannot combine {Currency} with {other.Currency}.");

    public override string ToString() => $"{Amount.ToString(CultureInfo.InvariantCulture)} {Currency}";
}

/// <summary>Debit = the party owes the merchant (عليه). Credit = the merchant owes the party (له).</summary>
public enum EntryDirection
{
    Debit = 1,
    Credit = 2,
}

public static class EntryDirectionExtensions
{
    public static EntryDirection Opposite(this EntryDirection direction) =>
        direction == EntryDirection.Debit ? EntryDirection.Credit : EntryDirection.Debit;

    public static decimal Sign(this EntryDirection direction) => direction == EntryDirection.Debit ? 1m : -1m;
}

/// <summary>Computed only, never stored as fact. Positive = on the party (عليه), negative = for the party (له).</summary>
public readonly record struct SignedBalance(decimal Value, CurrencyCode Currency)
{
    public static SignedBalance Zero(CurrencyCode currency) => new(0m, currency);

    public SignedBalance Apply(EntryDirection direction, Money amount)
    {
        Guard.Against(amount.Currency != Currency, "C01.CurrencyMismatch",
            $"Cannot apply {amount.Currency} to a {Currency} balance.");
        return this with { Value = Value + direction.Sign() * amount.Amount };
    }

    public bool IsZero => Value == 0m;

    /// <summary>The direction and absolute money of this balance (Debit when zero).</summary>
    public (EntryDirection Direction, Money Amount) Split() =>
        (Value < 0 ? EntryDirection.Credit : EntryDirection.Debit, new Money(Math.Abs(Value), Currency));
}
