using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Application;
using Platform.Infrastructure.Persistence;

namespace Platform.Application.Tests;

/// <summary>
/// When PLATFORM_TEST_DB is set (CI: a PostgreSQL 17 service), every TestApp gets its own database cloned from a migrated
/// template, so the same use-case tests run against the real schema, triggers and constraints. Otherwise: the in-memory store.
/// </summary>
internal static class TestDatabase
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("PLATFORM_TEST_DB");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _template;

    public static bool Enabled => !string.IsNullOrWhiteSpace(Server);

    public static IPlatformStore CreateStore()
    {
        if (!Enabled) return new InMemoryStore();
        return new PostgresStore(NpgsqlDataSource.Create(CreateDatabaseAsync().GetAwaiter().GetResult()));
    }

    private static string With(string database) => new NpgsqlConnectionStringBuilder(Server) { Database = database, Pooling = true }.ConnectionString;

    private static async Task<string> CreateDatabaseAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_template is null)
            {
                var template = $"platform_tpl_{Guid.NewGuid():N}";
                await ExecAsync($"CREATE DATABASE \"{template}\"");
                await using (var source = NpgsqlDataSource.Create(With(template)))
                    await new MigrationRunner(source, NullLogger<MigrationRunner>.Instance).MigrateAsync();
                NpgsqlConnection.ClearAllPools();   // CREATE DATABASE … TEMPLATE needs no open connections to the template
                _template = template;
            }
            var name = $"platform_t_{Guid.NewGuid():N}";
            await ExecAsync($"CREATE DATABASE \"{name}\" TEMPLATE \"{_template}\"");
            return With(name);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task ExecAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
