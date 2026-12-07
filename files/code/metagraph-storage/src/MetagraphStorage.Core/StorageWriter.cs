using System.Threading.Channels;
using Dapper;
using Npgsql;

namespace MetagraphStorage;

/// <summary>Куда среда агентов отправляет ChangeSet. Сейчас — писатель в процессе; позже — клиент POST /changesets.</summary>
public interface IChangeSetSink
{
    Task<CommitResult> SubmitAsync(ChangeSet cs);
}

public sealed class StorageWriterOptions
{
    /// <summary>Размер ограниченной очереди (раздел 7.2); при переполнении — WriterBusyException.</summary>
    public int QueueCapacity { get; init; } = 1000;
    public int MaxOpsPerChangeSet { get; init; } = ChangeSet.MaxOpsDefault;
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// Единственный писатель (раздел 7.2): ограниченная очередь в памяти, одно выделенное соединение
/// Npgsql с Pooling=false и сессионная advisory-блокировка, которая не даёт второму экземпляру
/// начать писать. Блокировка и запись идут через одно соединение: при его разрыве пропадают вместе.
/// Ответ клиенту — только после коммита.
/// </summary>
public sealed class StorageWriter : IChangeSetSink, IAsyncDisposable
{
    public const long WriterLockKey = 0x4D47_5752; // «MGWR»

    private readonly NpgsqlConnectionStringBuilder _csb;
    private readonly StorageWriterOptions _opt;
    private readonly Channel<Work> _queue;
    private NpgsqlConnection? _conn;
    private MonotonicClock _clock = new();
    private Task? _worker;
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _accepting;

    private sealed record Work(ChangeSet Cs, TaskCompletionSource<CommitResult> Done);

    public StorageWriter(string connectionString, StorageWriterOptions? options = null)
    {
        _opt = options ?? new();
        _csb = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        _queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(_opt.QueueCapacity)
        { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    }

    /// <summary>Держит ли экземпляр блокировку писателя (для /health, раздел 8).</summary>
    public bool HoldsLock => _accepting;
    public int QueueLength => _queue.Reader.Count;

    /// <summary>Подключается, берёт сессионную блокировку и запускает фиксацию. Если блокировка занята —
    /// WriterLockNotAcquiredException: второй экземпляр отвечает на запись 503.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await ConnectAsync(ct);
        _worker = Task.Run(RunAsync);
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(_csb.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            var got = await conn.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(@k)", new { k = WriterLockKey });
            if (!got) throw new WriterLockNotAcquiredException();
            _clock = await MonotonicClock.LoadAsync(conn);
        }
        catch { await conn.DisposeAsync(); throw; }
        _conn = conn;
        _accepting = true;
    }

    /// <summary>Поставить ChangeSet в очередь. Бросает WriterBusyException (очередь полна) или
    /// WriterUnavailableException (нет блокировки/переподключение) — клиент повторяет с тем же changeset_id.</summary>
    public Task<CommitResult> SubmitAsync(ChangeSet cs)
    {
        if (!_accepting) throw new WriterUnavailableException("писатель не принимает запись");
        var w = new Work(cs, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_queue.Writer.TryWrite(w)) throw new WriterBusyException();
        return w.Done.Task;
    }

    private async Task RunAsync()
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync())
            {
                while (reader.TryRead(out var w))
                {
                    if (!_accepting) { w.Done.TrySetException(new WriterUnavailableException("писатель переподключается")); continue; }
                    try
                    {
                        w.Done.TrySetResult(await ChangeSetApplier.ApplyAsync(_conn!, w.Cs, _clock, _opt.MaxOpsPerChangeSet));
                    }
                    catch (ChangeSetRejectedException e) { w.Done.TrySetException(e); }
                    catch (Exception e) when (_conn is null || _conn.State != System.Data.ConnectionState.Open || e is NpgsqlException { IsTransient: true } || e is System.IO.IOException)
                    {
                        // Соединение потеряно — вместе с ним потеряна блокировка. Не принимаем запись,
                        // отвечаем «повторите» всем в очереди и переподключаемся (7.2).
                        _accepting = false;
                        w.Done.TrySetException(new WriterUnavailableException("соединение писателя потеряно, повторите", e));
                        await ReconnectAsync();
                    }
                    catch (Exception e) { w.Done.TrySetException(e); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReconnectAsync()
    {
        try { if (_conn is not null) await _conn.DisposeAsync(); } catch { /* уже разорвано */ }
        _conn = null;
        while (!_stop.IsCancellationRequested)
        {
            try { await ConnectAsync(_stop.Token); return; }
            catch (OperationCanceledException) { return; }
            catch { try { await Task.Delay(_opt.ReconnectDelay, _stop.Token); } catch (OperationCanceledException) { return; } }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _accepting = false;
        _queue.Writer.TryComplete();
        if (_worker is not null)
        {
            // Дожимаем очередь: принятые ChangeSet завершаются результатом или ошибкой.
            await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(10)));
        }
        _stop.Cancel();
        if (_conn is not null)
        {
            try { await _conn.ExecuteAsync("SELECT pg_advisory_unlock(@k)", new { k = WriterLockKey }); } catch { }
            await _conn.DisposeAsync();
        }
    }
}
