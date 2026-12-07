using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MetagraphAgents;

/// <summary>
/// Фоновая служба среды агентов (раздел 12.6): один цикл «распознать — выполнить» в BackgroundService.
/// За один шаг: применить новые события outbox к рабочей памяти, пересопоставить шаблоны, исполнить одну активацию.
/// Пула исполнителей нет намеренно: писатель в хранилище один, а следующую активацию можно выбирать только
/// после того, как сеть увидела результат предыдущей. Параллельное исполнение (акторы) возможно позже —
/// для агентов с непересекающимися областями; интерфейс исполнителя (IActivationExecutor) для этого абстрактный.
/// </summary>
public sealed class AgentHost(RuleEngine engine, NpgsqlDataSource ds, ILogger<AgentHost>? log = null) : BackgroundService
{
    /// <summary>Запасной опрос outbox, если NOTIFY потерялся (раздел 11).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using var wake = await OutboxWake.StartAsync(ds, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var (events, activation, _) = await engine.StepAsync(ct);
                    if (events > 0 || activation is not null) continue;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // сбой чтения событий или служебных таблиц: рабочая память могла разойтись с хранилищем,
                    // поэтому после паузы среда загружается заново (пересинхронизация)
                    log?.LogError(e, "сбой цикла среды агентов, пересинхронизация через {Interval}", PollInterval);
                    await Task.Delay(PollInterval, ct);
                    try { await engine.InitializeAsync(); }
                    catch (Exception e2) when (e2 is not OperationCanceledException) { log?.LogError(e2, "пересинхронизация не удалась"); }
                    continue;
                }
                // делать нечего: ждём NOTIFY, запасного опроса или времени ближайшей отложенной активации
                var wait = PollInterval;
                if (engine.Agenda.NextReadyAt is { } at)
                {
                    var until = at - DateTime.UtcNow;
                    wait = until <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : until < wait ? until : wait;
                }
                await wake.WaitAsync(wait, ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}

/// <summary>LISTEN/NOTIFY только будит consumer; читается всегда outbox (раздел 11).</summary>
internal sealed class OutboxWake : IAsyncDisposable
{
    private readonly SemaphoreSlim _signal = new(0);
    private NpgsqlConnection? _conn;
    private Task? _pump;
    private readonly CancellationTokenSource _cts = new();

    public static async Task<OutboxWake> StartAsync(NpgsqlDataSource ds, CancellationToken ct)
    {
        var w = new OutboxWake();
        try
        {
            w._conn = await ds.OpenConnectionAsync(ct);
            w._conn.Notification += (_, _) => { if (w._signal.CurrentCount == 0) w._signal.Release(); };
            await using (var cmd = new NpgsqlCommand("LISTEN mg_outbox", w._conn)) await cmd.ExecuteNonQueryAsync(ct);
            w._pump = Task.Run(async () =>
            {
                try { while (!w._cts.IsCancellationRequested) await w._conn.WaitAsync(w._cts.Token); }
                catch { /* соединение потеряно или остановка: остаётся запасной опрос */ }
            });
        }
        catch { /* без LISTEN работает опрос */ }
        return w;
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct) => await _signal.WaitAsync(timeout, ct);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_conn is not null) await _conn.DisposeAsync();
        if (_pump is not null) try { await _pump; } catch { }
    }
}

public static class AgentServiceCollectionExtensions
{
    /// <summary>Подключить среду агентов. Нужны зарегистрированные NpgsqlDataSource и IChangeSetSink.</summary>
    public static IServiceCollection AddMetagraphAgents(this IServiceCollection services, RuleEngineOptions? options = null)
    {
        services.AddSingleton(sp => new RuleEngine(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<MetagraphStorage.IChangeSetSink>(), options));
        services.AddHostedService<AgentHost>();
        return services;
    }
}
