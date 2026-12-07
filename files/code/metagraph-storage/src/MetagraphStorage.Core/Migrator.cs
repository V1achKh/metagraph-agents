using System.Reflection;
using Dapper;
using Npgsql;

namespace MetagraphStorage;

/// <summary>Версионируемые SQL-миграции при старте сервиса (раздел 14).</summary>
public static class Migrator
{
    private const long MigrationLockKey = 0x4D47_4D49; // «MGMI»

    public static async Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource ds)
    {
        var applied = new List<string>();
        await using var conn = await ds.OpenConnectionAsync();
        await conn.ExecuteAsync("SELECT pg_advisory_lock(@k)", new { k = MigrationLockKey });
        try
        {
            await conn.ExecuteAsync("CREATE TABLE IF NOT EXISTS schema_migrations(version text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())");
            var done = (await conn.QueryAsync<string>("SELECT version FROM schema_migrations")).ToHashSet();
            var asm = typeof(Migrator).Assembly;
            var names = asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).OrderBy(n => n, StringComparer.Ordinal);
            foreach (var res in names)
            {
                var version = res[(res.LastIndexOf("Migrations.", StringComparison.Ordinal) + "Migrations.".Length)..^4];
                if (done.Contains(version)) continue;
                using var reader = new StreamReader(asm.GetManifestResourceStream(res)!);
                var sql = await reader.ReadToEndAsync();
                await using var tx = await conn.BeginTransactionAsync();
                await conn.ExecuteAsync(sql, transaction: tx);
                await conn.ExecuteAsync("INSERT INTO schema_migrations(version) VALUES (@version)", new { version }, tx);
                await tx.CommitAsync();
                applied.Add(version);
            }
        }
        finally { await conn.ExecuteAsync("SELECT pg_advisory_unlock(@k)", new { k = MigrationLockKey }); }
        return applied;
    }
}
