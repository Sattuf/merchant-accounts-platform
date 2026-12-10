using Microsoft.AspNetCore.Identity;
using Platform.Application;
using Platform.Domain.SharedKernel;

namespace Platform.Infrastructure.Services;

/// <summary>Business "today" is the Damascus calendar day (assumption A2).</summary>
public sealed class SystemClock : IClock
{
    private static readonly TimeZoneInfo Zone = FindZone();

    private static TimeZoneInfo FindZone()
    {
        foreach (var id in new[] { "Asia/Damascus", "Syria Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("UTC+3", TimeSpan.FromHours(3), "UTC+3", "UTC+3");
    }

    public DateTimeOffset Now => DateTimeOffset.UtcNow;

    public BusinessDate Today => new(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime));
}

/// <summary>PBKDF2 hashes in the ASP.NET Core Identity format (version 3).</summary>
public sealed class IdentityPasswordHasher : IPasswordHasher
{
    private static readonly PasswordHasher<object> Hasher = new();
    private static readonly object User = new();

    public string Hash(string password) => Hasher.HashPassword(User, password);

    public bool Verify(string hash, string password)
    {
        try { return Hasher.VerifyHashedPassword(User, hash, password) != PasswordVerificationResult.Failed; }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }
}

/// <summary>Files under one root folder. Keys are relative paths made by the application; anything escaping the root is refused.</summary>
public sealed class LocalFileStorage(string root) : IFileStorage
{
    private readonly string _root = Path.GetFullPath(root);

    private string PathOf(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(key))
            throw new ArgumentException("Invalid storage key.", nameof(key));
        var full = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Invalid storage key.", nameof(key));
        return full;
    }

    public async Task SaveAsync(string key, Stream content, CancellationToken ct = default)
    {
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);   // never overwrite (X01)
        await content.CopyToAsync(file, ct);
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken ct = default)
    {
        var path = PathOf(key);
        return Task.FromResult<Stream?>(File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null);
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var path = PathOf(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}

/// <summary>Files in memory (tests, demo mode).</summary>
public sealed class InMemoryFileStorage : IFileStorage
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public async Task SaveAsync(string key, Stream content, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        if (!_files.TryAdd(key, buffer.ToArray())) throw new IOException($"File {key} already exists.");
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken ct = default) =>
        Task.FromResult<Stream?>(_files.TryGetValue(key, out var bytes) ? new MemoryStream(bytes, writable: false) : null);

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        _files.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
