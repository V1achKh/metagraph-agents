using System.Diagnostics;
using Dapper;
using MetagraphStorage;
using Npgsql;

namespace MetagraphStorage.Tests;

/// <summary>
/// Реальный PostgreSQL для тестов (раздел 14: интеграционные тесты на настоящей БД).
/// Если задана MG_TEST_CONNECTION — используем её (БД должна быть пустой и одноразовой).
/// Иначе поднимаем временный кластер из установленного PostgreSQL (initdb/pg_ctl; под root — от пользователя postgres).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private string? _dir;
    private string? _pgBin;
    public string ConnectionString { get; private set; } = "";
    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var env = Environment.GetEnvironmentVariable("MG_TEST_CONNECTION");
        if (!string.IsNullOrEmpty(env)) ConnectionString = env;
        else StartTemporaryCluster();
        DataSource = NpgsqlDataSource.Create(ConnectionString);
        await Migrator.MigrateAsync(DataSource);
    }

    private void StartTemporaryCluster()
    {
        _pgBin = Directory.GetDirectories("/usr/lib/postgresql").OrderByDescending(d => d).Select(d => Path.Combine(d, "bin")).FirstOrDefault(Directory.Exists)
                 ?? throw new InvalidOperationException("PostgreSQL не найден: задайте MG_TEST_CONNECTION");
        _dir = Path.Combine(Path.GetTempPath(), "mgpg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var asRoot = Environment.UserName == "root";
        if (asRoot) Sh("chown", $"postgres {_dir}");
        var port = new Random().Next(20000, 40000);
        Pg("initdb", $"-D {_dir}/data -A trust -U postgres -E UTF8 --locale=C.UTF-8", asRoot);
        Pg("pg_ctl", $"-D {_dir}/data -o \"-p {port} -k {_dir} -c listen_addresses=127.0.0.1 -c fsync=off\" -l {_dir}/log -w start", asRoot);
        ConnectionString = $"Host=127.0.0.1;Port={port};Username=postgres;Database=postgres;Include Error Detail=true";
    }

    private void Pg(string tool, string args, bool asRoot)
    {
        if (asRoot) Sh("runuser", $"-u postgres -- {_pgBin}/{tool} {args}");
        else Sh($"{_pgBin}/{tool}", args);
    }

    private static void Sh(string file, string args)
    {
        var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{file} {args}: {err}");
    }

    /// <summary>Очистить данные между тестами (справочники и схема остаются).</summary>
    public async Task ResetAsync()
    {
        await using var c = await DataSource.OpenConnectionAsync();
        await c.ExecuteAsync(@"TRUNCATE nodes, applied_changesets, outbox, consumer_offsets, dead_letters, timetable,
                                       rule_activations, rule_runs RESTART IDENTITY CASCADE;
                               ALTER SEQUENCE commit_seq_seq RESTART;
                               UPDATE outbox_purge_mark SET max_purged_commit_seq = 0;");
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        if (_dir is null) return;
        try { Pg("pg_ctl", $"-D {_dir}/data -m immediate stop", Environment.UserName == "root"); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }
}

[CollectionDefinition("pg")]
public sealed class PgCollection : ICollectionFixture<PostgresFixture>;
