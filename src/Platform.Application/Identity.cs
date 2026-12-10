using System.Security.Cryptography;
using Platform.Domain.SharedKernel;

namespace Platform.Application;

/// <summary>An operator of the platform. v1 runs with one PlatformAdmin (the central accountant).</summary>
public sealed class AppUser
{
    public UserId Id { get; init; }
    public string Email { get; init; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? TotpSecret { get; set; }
    public string? PendingTotpSecret { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsPlatformAdmin { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastLoginAt { get; set; }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
}

/// <summary>RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30-second steps), RFC 4648 base32 secrets. No package needed.</summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    public static string Uri(string secret, string account, string issuer = "Merchant Accounts") =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer={System.Uri.EscapeDataString(issuer)}&digits=6&period=30";

    /// <summary>Accepts the current step and one step either side (clock drift).</summary>
    public static bool Verify(string secret, string? code, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var digits = code.Trim().Replace(" ", "", StringComparison.Ordinal);
        if (digits.Length != 6 || !digits.All(char.IsAsciiDigit)) return false;
        var step = now.ToUnixTimeSeconds() / 30;
        for (var offset = -1; offset <= 1; offset++)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(Compute(secret, step + offset)),
                    System.Text.Encoding.ASCII.GetBytes(digits)))
                return true;
        }
        return false;
    }

    public static string Compute(string secret, long step)
    {
        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(FromBase32(secret), counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string ToBase32(byte[] data)
    {
        var sb = new System.Text.StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string text)
    {
        var clean = text.Trim().TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean)
        {
            var value = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0) throw new FormatException("Invalid base32 character.");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return [.. output];
    }
}

public sealed record UserView(Guid Id, string Email, string DisplayName, bool TotpEnabled, bool IsPlatformAdmin);

public sealed record TotpSetupView(string Secret, string Uri);

public sealed class AuthService(IPlatformStore store, IPasswordHasher hasher, IClock clock)
{
    public const int MinPasswordLength = 12;

    /// <summary>Creates the first PlatformAdmin when no user exists yet (first start). Returns false when users already exist.</summary>
    public async Task<bool> EnsureAdminAsync(string email, string password, string displayName, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        if (await s.CountUsersAsync(ct) > 0) return false;
        ValidatePassword(password);
        Guard.Against(string.IsNullOrWhiteSpace(email) || !email.Contains('@'), "AUTH.InvalidEmail", "A valid email is required.");
        await s.AddUserAsync(new AppUser
        {
            Id = UserId.New(),
            Email = AppUser.NormalizeEmail(email),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "المحاسب" : displayName.Trim(),
            PasswordHash = hasher.Hash(password),
            IsPlatformAdmin = true,
            CreatedAt = clock.Now,
        }, ct);
        await s.CommitAsync(ct);
        return true;
    }

    public async Task<UserView> LoginAsync(string email, string password, string? totpCode, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(null, ct);
        var user = await s.FindUserByEmailAsync(AppUser.NormalizeEmail(email ?? ""), ct);
        // Same failure for unknown user and wrong password; still hash once to keep timing similar.
        if (user is null || !user.IsActive)
        {
            hasher.Verify(DummyHash.Value, password ?? "");
            throw new AuthenticationFailedException("AUTH.InvalidCredentials");
        }
        if (!hasher.Verify(user.PasswordHash, password ?? "")) throw new AuthenticationFailedException("AUTH.InvalidCredentials");
        if (user.TotpSecret is { } secret)
        {
            if (string.IsNullOrWhiteSpace(totpCode)) throw new AuthenticationFailedException("AUTH.TotpRequired");
            if (!Totp.Verify(secret, totpCode, clock.Now)) throw new AuthenticationFailedException("AUTH.InvalidCredentials");
        }
        user.LastLoginAt = clock.Now;
        await s.UpdateUserAsync(user, ct);
        await s.CommitAsync(ct);
        return ToView(user);
    }

    public async Task<UserView?> GetAsync(UserId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(id, ct);
        var user = await s.GetUserAsync(id, ct);
        return user is { IsActive: true } ? ToView(user) : null;
    }

    public async Task<TotpSetupView> BeginTotpSetupAsync(UserId id, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(id, ct);
        var user = await s.GetUserAsync(id, ct) ?? throw new NotFoundException("User");
        user.PendingTotpSecret = Totp.NewSecret();
        await s.UpdateUserAsync(user, ct);
        await s.CommitAsync(ct);
        return new TotpSetupView(user.PendingTotpSecret, Totp.Uri(user.PendingTotpSecret, user.Email));
    }

    public async Task<UserView> EnableTotpAsync(UserId id, string code, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(id, ct);
        var user = await s.GetUserAsync(id, ct) ?? throw new NotFoundException("User");
        Guard.Against(user.PendingTotpSecret is null, "AUTH.TotpNotStarted", "Start TOTP setup first.");
        Guard.Against(!Totp.Verify(user.PendingTotpSecret!, code, clock.Now), "AUTH.InvalidTotp", "The code is not valid.");
        user.TotpSecret = user.PendingTotpSecret;
        user.PendingTotpSecret = null;
        await s.UpdateUserAsync(user, ct);
        await s.CommitAsync(ct);
        return ToView(user);
    }

    public async Task<UserView> DisableTotpAsync(UserId id, string password, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(id, ct);
        var user = await s.GetUserAsync(id, ct) ?? throw new NotFoundException("User");
        Guard.Against(!hasher.Verify(user.PasswordHash, password ?? ""), "AUTH.InvalidPassword", "The password is not correct.");
        user.TotpSecret = null;
        user.PendingTotpSecret = null;
        await s.UpdateUserAsync(user, ct);
        await s.CommitAsync(ct);
        return ToView(user);
    }

    public async Task ChangePasswordAsync(UserId id, string current, string next, CancellationToken ct = default)
    {
        await using var s = await store.BeginAsync(id, ct);
        var user = await s.GetUserAsync(id, ct) ?? throw new NotFoundException("User");
        Guard.Against(!hasher.Verify(user.PasswordHash, current ?? ""), "AUTH.InvalidPassword", "The password is not correct.");
        ValidatePassword(next);
        user.PasswordHash = hasher.Hash(next);
        await s.UpdateUserAsync(user, ct);
        await s.CommitAsync(ct);
    }

    private static void ValidatePassword(string password) =>
        Guard.Against(string.IsNullOrEmpty(password) || password.Length < MinPasswordLength, "AUTH.WeakPassword",
            $"Passwords need at least {MinPasswordLength} characters.");

    private static UserView ToView(AppUser user) =>
        new(user.Id.Value, user.Email, user.DisplayName, user.TotpSecret is not null, user.IsPlatformAdmin);

    private sealed class DummyHash
    {
        // A valid hash of a random password, used only to equalize timing for unknown users.
        internal static string Value { get; set; } = "";
    }

    /// <summary>Call once at startup with any hash produced by the configured hasher.</summary>
    public void PrimeTimingHash() => DummyHash.Value = hasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
}
