using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;

namespace Platform.Domain.Tenancy;

/// <summary>Defined here (not in Statements) because merchant and party defaults reference it, and Statements depends on Tenancy.</summary>
public enum StatementDisplayMode
{
    PerCurrency = 1,
    Consolidated = 2,
}

public sealed record MerchantSettings(
    RatePolicy DefaultRatePolicy,
    ByDirectionMapping ByDirection,
    StatementDisplayMode DefaultStatementDisplayMode)
{
    public static MerchantSettings Default { get; } =
        new(RatePolicy.Mid, ByDirectionMapping.Default, StatementDisplayMode.PerCurrency);
}

public sealed class Merchant : AggregateRoot<MerchantId>
{
    public string Name { get; private set; } = "";
    public MerchantSettings Settings { get; private set; } = MerchantSettings.Default;
    public DateTimeOffset CreatedAt { get; private init; }
    public UserId CreatedBy { get; private init; }

    private Merchant() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static Merchant Restore(MerchantId id, string name, MerchantSettings settings, DateTimeOffset createdAt, UserId createdBy) =>
        new() { Id = id, Name = name, Settings = settings, CreatedAt = createdAt, CreatedBy = createdBy };

    public static Merchant Create(string name, UserId createdBy, DateTimeOffset now, MerchantSettings? settings = null)
    {
        var merchant = new Merchant
        {
            Id = MerchantId.New(),
            Name = Guard.NotBlank(name, "MERCHANT.NameRequired", "Merchant name is required."),
            Settings = settings ?? MerchantSettings.Default,
            CreatedAt = Guard.Utc(now),
            CreatedBy = createdBy,
        };
        merchant.Raise(new MerchantCreated(merchant.Id, merchant.Name, merchant.CreatedAt));
        return merchant;
    }

    public void Rename(string name) =>
        Name = Guard.NotBlank(name, "MERCHANT.NameRequired", "Merchant name is required.");

    /// <summary>Changing defaults affects new transactions only; posted ones keep their frozen snapshots.</summary>
    public void ChangeSettings(MerchantSettings settings) => Settings = settings;
}

public sealed record MerchantCreated(MerchantId MerchantId, string Name, DateTimeOffset OccurredAt) : IDomainEvent;
