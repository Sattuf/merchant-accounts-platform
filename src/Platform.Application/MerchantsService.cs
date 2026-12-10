using Platform.Domain.Currency;
using Platform.Domain.Parties;
using Platform.Domain.SharedKernel;
using Platform.Domain.Tenancy;

namespace Platform.Application;

public sealed record MerchantSettingsInput(string? DefaultRatePolicy, string? ByDirectionOnReceive, string? ByDirectionOnPay, string? DefaultStatementDisplayMode);

public sealed record CreateMerchantRequest(string Name, MerchantSettingsInput? Settings);

public sealed record UpdateMerchantRequest(string Name, MerchantSettingsInput Settings);

public sealed record CreatePartyRequest(string DisplayName, bool IsCustomer, bool IsSupplier, string? RatePolicy, string? StatementDisplayMode,
    IReadOnlyList<string>? Aliases);

public sealed record UpdatePartyRequest(string DisplayName, bool IsCustomer, bool IsSupplier, string? RatePolicy, string? StatementDisplayMode);

public sealed class MerchantsService(IPlatformStore store, IClock clock, PlatformOptions options)
{
    public async Task<IReadOnlyList<MerchantView>> ListAsync(CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var merchants = await s.ListMerchantsAsync(ct);
        var result = new List<MerchantView>();
        foreach (var m in merchants.OrderBy(m => m.Name, StringComparer.CurrentCulture))
        {
            result.Add(m.ToView((await s.ListPartiesAsync(m.Id, ct)).Count));
        }
        return result;
    }

    public async Task<MerchantView> GetAsync(MerchantId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var merchant = await s.GetMerchantAsync(id, ct) ?? throw new NotFoundException("Merchant");
        return merchant.ToView((await s.ListPartiesAsync(id, ct)).Count);
    }

    public async Task<MerchantView> CreateAsync(CreateMerchantRequest request, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        var merchant = Merchant.Create(request.Name, by, clock.Now, ParseSettings(request.Settings, MerchantSettings.Default));
        await using var s = await store.BeginAsync(by, ct);
        await s.AddMerchantAsync(merchant, ct);
        await s.CommitAsync(ct);
        return merchant.ToView(0);
    }

    public async Task<MerchantView> UpdateAsync(MerchantId id, UpdateMerchantRequest request, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var merchant = await s.GetMerchantAsync(id, ct) ?? throw new NotFoundException("Merchant");
        merchant.Rename(request.Name);
        merchant.ChangeSettings(ParseSettings(request.Settings, merchant.Settings));
        await s.UpdateMerchantAsync(merchant, ct);
        await s.CommitAsync(ct);
        return merchant.ToView((await s.ListPartiesAsync(id, ct)).Count);
    }

    // ───── Parties ─────

    public async Task<IReadOnlyList<PartySummaryView>> ListPartiesAsync(MerchantId merchantId, string? search, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var parties = await s.ListPartiesAsync(merchantId, ct);
        var balances = await s.ListBalancesAsync(merchantId, ct);
        var term = string.IsNullOrWhiteSpace(search) ? null : Party.NormalizeName(search);
        return parties
            .Where(p => term is null || p.Aliases.Any(a => a.NormalizedAlias.Contains(term, StringComparison.Ordinal)))
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCulture)
            .Select(p => p.ToSummary(merchant.Settings, balances, options.Currencies))
            .ToList();
    }

    public async Task<PartySummaryView> CreatePartyAsync(MerchantId merchantId, CreatePartyRequest request, UserId by, CancellationToken ct = default)
    {
        Guard.Actor(by);
        await using var s = await store.BeginAsync(by, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = Party.Create(merchantId, request.DisplayName, Roles(request.IsCustomer, request.IsSupplier), clock.Now);
        party.ChangeRatePolicy(Input.OptionalEnum<RatePolicy>(request.RatePolicy, "ratePolicy"), clock.Now);
        party.ChangeStatementDisplayMode(Input.OptionalEnum<StatementDisplayMode>(request.StatementDisplayMode, "statementDisplayMode"));
        foreach (var alias in request.Aliases ?? []) if (!string.IsNullOrWhiteSpace(alias)) party.AddAlias(alias);
        await s.AddPartyAsync(party, ct);
        await s.CommitAsync(ct);
        return party.ToSummary(merchant.Settings, [], options.Currencies);
    }

    public async Task<PartySummaryView> UpdatePartyAsync(MerchantId merchantId, PartyId partyId, UpdatePartyRequest request, UserId by,
        CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        party.Rename(request.DisplayName);
        party.ChangeRoles(Roles(request.IsCustomer, request.IsSupplier));
        party.ChangeRatePolicy(Input.OptionalEnum<RatePolicy>(request.RatePolicy, "ratePolicy"), clock.Now);
        party.ChangeStatementDisplayMode(Input.OptionalEnum<StatementDisplayMode>(request.StatementDisplayMode, "statementDisplayMode"));
        await s.UpdatePartyAsync(party, ct);
        await s.CommitAsync(ct);
        return party.ToSummary(merchant.Settings, await s.ListBalancesAsync(merchantId, ct), options.Currencies);
    }

    public async Task<PartySummaryView> AddAliasAsync(MerchantId merchantId, PartyId partyId, string alias, UserId by, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(by, ct);
        var merchant = await s.GetMerchantAsync(merchantId, ct) ?? throw new NotFoundException("Merchant");
        var party = await s.GetPartyAsync(merchantId, partyId, ct) ?? throw new NotFoundException("Party");
        party.AddAlias(alias);
        await s.UpdatePartyAsync(party, ct);
        await s.CommitAsync(ct);
        return party.ToSummary(merchant.Settings, await s.ListBalancesAsync(merchantId, ct), options.Currencies);
    }

    private static PartyRole Roles(bool customer, bool supplier) =>
        (customer ? PartyRole.Customer : 0) | (supplier ? PartyRole.Supplier : 0);

    private static MerchantSettings ParseSettings(MerchantSettingsInput? input, MerchantSettings current)
    {
        if (input is null) return current;
        return new MerchantSettings(
            Input.OptionalEnum<RatePolicy>(input.DefaultRatePolicy, "defaultRatePolicy") ?? current.DefaultRatePolicy,
            new ByDirectionMapping(
                Input.OptionalEnum<RateSide>(input.ByDirectionOnReceive, "byDirectionOnReceive") ?? current.ByDirection.OnReceive,
                Input.OptionalEnum<RateSide>(input.ByDirectionOnPay, "byDirectionOnPay") ?? current.ByDirection.OnPay),
            Input.OptionalEnum<StatementDisplayMode>(input.DefaultStatementDisplayMode, "defaultStatementDisplayMode") ?? current.DefaultStatementDisplayMode);
    }
}
