using System.Globalization;
using System.Text;
using Platform.Domain.Currency;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Domain.Parties;

[Flags]
public enum PartyRole
{
    Customer = 1,
    Supplier = 2,
}

public sealed record PartyAlias(string Alias, string NormalizedAlias);

/// <summary>A customer or supplier of one merchant. The same person at two merchants is two separate parties (no sharing).</summary>
public sealed class Party : AggregateRoot<PartyId>
{
    private readonly List<PartyAlias> _aliases = [];

    public MerchantId MerchantId { get; private init; }
    public string DisplayName { get; private set; } = "";
    public PartyRole Roles { get; private set; }
    public RatePolicy? RatePolicy { get; private set; }
    public StatementDisplayMode? StatementDisplayMode { get; private set; }
    public IReadOnlyList<PartyAlias> Aliases => _aliases.AsReadOnly();
    public DateTimeOffset CreatedAt { get; private init; }

    private Party() { }

    // Persistence only: rebuilds a stored aggregate without raising events. Visible to Platform.Infrastructure.
    internal static Party Restore(PartyId id, MerchantId merchantId, string displayName, PartyRole roles, RatePolicy? ratePolicy,
        StatementDisplayMode? displayMode, IEnumerable<PartyAlias> aliases, DateTimeOffset createdAt)
    {
        var party = new Party
        {
            Id = id, MerchantId = merchantId, DisplayName = displayName, Roles = roles, RatePolicy = ratePolicy,
            StatementDisplayMode = displayMode, CreatedAt = createdAt,
        };
        party._aliases.AddRange(aliases);
        return party;
    }

    public static Party Create(MerchantId merchantId, string displayName, PartyRole roles, DateTimeOffset now)
    {
        Guard.Against(roles == 0 || (roles & ~(PartyRole.Customer | PartyRole.Supplier)) != 0,
            "PARTY.InvalidRoles", "A party must be a customer, a supplier, or both.");
        var party = new Party
        {
            Id = PartyId.New(),
            MerchantId = merchantId,
            DisplayName = Guard.NotBlank(displayName, "PARTY.NameRequired", "Party name is required."),
            Roles = roles,
            CreatedAt = Guard.Utc(now),
        };
        party.AddAlias(party.DisplayName);
        party.Raise(new PartyCreated(party.Id, merchantId, party.DisplayName, party.CreatedAt));
        return party;
    }

    public void Rename(string displayName)
    {
        DisplayName = Guard.NotBlank(displayName, "PARTY.NameRequired", "Party name is required.");
        AddAlias(DisplayName);
    }

    public void ChangeRoles(PartyRole roles)
    {
        Guard.Against(roles == 0 || (roles & ~(PartyRole.Customer | PartyRole.Supplier)) != 0,
            "PARTY.InvalidRoles", "A party must be a customer, a supplier, or both.");
        Roles = roles;
    }

    /// <summary>Adds an alternative spelling used on paper. Duplicates (after normalization) are ignored.</summary>
    public void AddAlias(string alias)
    {
        var trimmed = Guard.NotBlank(alias, "PARTY.AliasRequired", "Alias is required.");
        var normalized = NormalizeName(trimmed);
        if (_aliases.Any(a => a.NormalizedAlias == normalized)) return;
        _aliases.Add(new PartyAlias(trimmed, normalized));
    }

    public bool IsKnownAs(string name) => _aliases.Any(a => a.NormalizedAlias == NormalizeName(name));

    /// <summary>Null means "use the merchant default". Applies to new transactions only.</summary>
    public void ChangeRatePolicy(RatePolicy? policy, DateTimeOffset now)
    {
        Guard.Against(policy is { } p && !Enum.IsDefined(p), "RATE.UnknownPolicy", "Unknown rate policy.");
        if (RatePolicy == policy) return;
        var previous = RatePolicy;
        RatePolicy = policy;
        Raise(new PartyRatePolicyChanged(Id, MerchantId, previous, policy, Guard.Utc(now)));
    }

    public void ChangeStatementDisplayMode(StatementDisplayMode? mode) => StatementDisplayMode = mode;

    public RatePolicy EffectiveRatePolicy(MerchantSettings merchant) => RateResolver.Effective(RatePolicy, merchant.DefaultRatePolicy);

    public StatementDisplayMode EffectiveStatementDisplayMode(MerchantSettings merchant) =>
        StatementDisplayMode ?? merchant.DefaultStatementDisplayMode;

    /// <summary>Arabic-aware normalization for name matching: unify alef/yaa/taa-marbuta, drop diacritics and tatweel, collapse spaces.</summary>
    public static string NormalizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim().Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;   // harakat, shadda
            var mapped = ch switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                'ؤ' => 'و',
                'ئ' => 'ي',
                'ـ' => '\0',                                            // tatweel
                _ => char.ToLowerInvariant(ch),
            };
            if (mapped == '\0') continue;
            if (char.IsWhiteSpace(mapped))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            sb.Append(mapped);
        }
        return sb.ToString().TrimEnd().Normalize(NormalizationForm.FormC);
    }
}

public sealed record PartyCreated(PartyId PartyId, MerchantId MerchantId, string DisplayName, DateTimeOffset OccurredAt) : IDomainEvent;
public sealed record PartyRatePolicyChanged(PartyId PartyId, MerchantId MerchantId, RatePolicy? Previous, RatePolicy? Current, DateTimeOffset OccurredAt) : IDomainEvent;
