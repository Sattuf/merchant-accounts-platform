using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Persistence;

/// <summary>
/// Applies the embedded db/migrations/*.sql files in name order, each once, recorded in schema_migrations.
/// An advisory lock keeps two starting instances from migrating at the same time.
/// </summary>
public sealed class MigrationRunner(NpgsqlDataSource dataSource, ILogger<MigrationRunner> logger)
{
    private const long LockKey = 0x4D45524348414E54;   // "MERCHANT"

    public static IReadOnlyList<(string Name, string Sql)> Embedded()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(n => (n["migrations.".Length..^".sql".Length], Read(assembly, n)))
            .ToList();
    }

    private static string Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<IReadOnlyList<string>> MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await Exec(connection, $"SELECT pg_advisory_lock({LockKey})", ct);
        try
        {
            await Exec(connection, "CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())", ct);
            var applied = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = new NpgsqlCommand("SELECT name FROM schema_migrations", connection))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) applied.Add(reader.GetString(0));

            // A database created by running 0001 by hand (before the runner existed) is adopted rather than re-created.
            if (applied.Count == 0 && await TableExists(connection, "merchants", ct))
            {
                await Exec(connection, "INSERT INTO schema_migrations (name) VALUES ('0001_initial')", ct);
                applied.Add("0001_initial");
            }

            var done = new List<string>();
            foreach (var (name, sql) in Embedded())
            {
                if (applied.Contains(name)) continue;
                logger.LogInformation("Applying migration {Migration}", name);
                await Exec(connection, sql, ct);   // each file carries its own BEGIN/COMMIT
                await Exec(connection, $"INSERT INTO schema_migrations (name) VALUES ('{name.Replace("'", "''", StringComparison.Ordinal)}')", ct);
                done.Add(name);
            }
            return done;
        }
        finally
        {
            await Exec(connection, $"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None);
        }
    }

    private static async Task<bool> TableExists(NpgsqlConnection connection, string table, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@t) IS NOT NULL", connection);
        cmd.Parameters.AddWithValue("t", table);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task Exec(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
