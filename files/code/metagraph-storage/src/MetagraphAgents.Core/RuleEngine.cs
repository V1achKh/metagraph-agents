using MetagraphAgents.Net;
using MetagraphStorage;
using Npgsql;

namespace MetagraphAgents;

/// <summary>
/// Ядро среды агентов: рабочая память + альфа-сеть + соединение + повестка (раздел 12.6).
/// Единственный потребитель outbox для среды. Цикл «распознать — выполнить»:
///   1) применить новые события к рабочей памяти и пересопоставить шаблоны (ProcessEventsAsync);
///   2) взять из повестки ОДНУ активацию по стратегии разрешения конфликтов;
///   3) исполнить её (запись ChangeSet) и вернуться к шагу 1.
/// Следующая активация берётся только после того, как сеть увидела результат предыдущей: поэтому работают
/// not («ещё не сделано»), salience (правило с большим приоритетом может отменить остальные) и симметричные совпадения.
/// От хранилища среде нужны: выгрузка графа при старте, лента изменений по порядку (outbox) и атомарная запись ChangeSet.
/// Цикл ведёт AgentHost (BackgroundService) или RunToQuiescenceAsync (тесты и демонстрации).
/// </summary>
public sealed class RuleEngine
{
    private readonly MetagraphReader _reader;
    private readonly AgentStateStore _state;
    private readonly IChangeSetSink _sink;
    private readonly RuleEngineOptions _opt;
    private readonly HashSet<(string, string)> _known = new();   // зеркало rule_activations: pending|fired|failed
    private readonly AlphaProjector _projector = new();
    private long _lastSeq, _savedSeq;
    private bool _initialized, _projectionDirty, _rulesChanged;
    private int _projectionFailures;

    public WorkingMemory Memory { get; } = new();
    public RuleNetwork Network { get; }
    public Agenda Agenda { get; } = new();
    public IActivationExecutor Executor { get; }
    public AgentStateStore State => _state;
    public long LastSeq => Volatile.Read(ref _lastSeq);
    private int _busy;
    /// <summary>Идёт шаг цикла (обработка событий или исполнение). Нужно, чтобы снаружи понять, что среда успокоилась.</summary>
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public RuleEngineOptions Options => _opt;
    /// <summary>Агенты, которые не удалось загрузить (испорченное описание), и ошибки проекции альфа-сети.</summary>
    public List<string> Problems { get; } = new();

    public RuleEngine(NpgsqlDataSource ds, IChangeSetSink sink, RuleEngineOptions? options = null)
    {
        _opt = options ?? new();
        _sink = sink;
        _reader = new MetagraphReader(ds);
        _state = new AgentStateStore(ds);
        Network = new RuleNetwork(Memory);
        Executor = new ActivationExecutor(Memory, sink, _state, Agenda, _opt);
    }

    // ------------------------------------------------------------------ старт / пересинхронизация

    /// <summary>Старт процесса (он же пересинхронизация, раздел 11): граф целиком загружается в рабочую память,
    /// агенты читаются из неё, совпадения вычисляются полным прогоном и сверяются с rule_activations,
    /// чтобы не срабатывать повторно.</summary>
    public async Task InitializeAsync()
    {
        var max = await _reader.MaxCommitSeqAsync();
        var snap = await _reader.SnapshotAsync(max == 0 ? AsOf.Latest : AsOf.Seq(max));
        await Memory.LoadAsync(snap);
        Network.Reset();
        _known.Clear();
        Agenda.Clear();
        _lastSeq = _savedSeq = max;

        var delta = Network.FillNew(await CompileMissingAsync());
        var rows = (await _state.LoadActivationsAsync()).ToDictionary(r => (r.RuleId, r.MatchKey));
        var commit = max == 0 ? null : await _reader.GetCommitAsync(max);
        var upserts = new List<ActivationRow>();
        var cleared = new List<(string, string)>();
        var activeKeys = new HashSet<(string, string)>();
        foreach (var m in delta.Activated)
        {
            var rule = Network.Rules[m.RuleId];
            activeKeys.Add((m.RuleId, m.Key));
            _known.Add((m.RuleId, m.Key));
            if (!rows.TryGetValue((m.RuleId, m.Key), out var row))
            {
                Agenda.Add(new Activation(rule, m, max, commit?.ChangeSetId, commit?.CascadeDepth ?? 0));
                upserts.Add(new ActivationRow(m.RuleId, m.Key, "pending", max));
            }
            else if (row.State == "pending")   // не успело исполниться до остановки: тот же commit_seq — тот же changeset_id
                Agenda.Add(new Activation(rule, m, row.CommitSeq, commit?.ChangeSetId, commit?.CascadeDepth ?? 0));
        }
        foreach (var row in rows.Values.Where(r => !activeKeys.Contains((r.RuleId, r.MatchKey))))
            cleared.Add((row.RuleId, row.MatchKey));
        await _state.AdvanceAsync(max, upserts, cleared);
        _initialized = true;
        _projector.Load(Memory);
        _projectionDirty = _opt.ProjectAlphaNetwork;
        _projectionFailures = 0;
        await ProjectAlphaAsync();
    }

    // ------------------------------------------------------------------ агенты

    /// <summary>Привести правила в сети в соответствие с агентами в рабочей памяти: лишние и изменённые убрать,
    /// недостающие скомпилировать. Возвращает новые правила (их ещё нужно заполнить: Network.FillNew).</summary>
    private async Task<List<CompiledRule>> CompileMissingAsync(List<Match>? retracted = null)
    {
        var errors = new List<string>();
        var loaded = await AgentCatalog.LoadAgentsAsync(Memory, errors);
        Problems.RemoveAll(p => p.StartsWith("агент "));
        Problems.AddRange(errors);
        var desired = loaded.SelectMany(a => a.Rules.Select(r => (Agent: a, Rule: r))).ToDictionary(x => x.Rule.RuleId);
        foreach (var (id, rule) in Network.Rules.ToList())
            if (!desired.TryGetValue(id, out var d) || d.Rule.Def.SourceJson != rule.Def.SourceJson || d.Agent.Def.SourceJson != rule.Agent.SourceJson
                || d.Rule.Order != rule.Order || ScopeSet.KeyOf(d.Agent.Scope) != (rule.View.Scope?.Key ?? ""))
            {
                retracted?.AddRange(Network.RemoveRule(id).Retracted);
                _rulesChanged = true;
            }
        var added = new List<CompiledRule>();
        foreach (var (id, d) in desired)
            if (!Network.Rules.ContainsKey(id))
                added.Add(Network.Compile(id, d.Agent.AgentId, d.Agent.Def, d.Rule.Def, d.Rule.Order, d.Agent.Scope));
        return added;
    }

    /// <summary>Агенты изменились этим ChangeSet: новые правила получают свои альфа-узлы и полный прогон только по себе (12.4).</summary>
    private async Task SyncAgentsAsync(long seq, Guid? csId, int depth)
    {
        var retracted = new List<Match>();
        _rulesChanged = false;
        var added = await CompileMissingAsync(retracted);
        if (added.Count == 0 && !_rulesChanged) return;
        var delta = Network.FillNew(added);
        await ApplyDeltaAsync(new NetworkDelta(delta.Activated, retracted.Concat(delta.Retracted).ToList()), seq, csId, depth);
        _projectionDirty = _opt.ProjectAlphaNetwork;
        _projectionFailures = 0;
    }

    private async Task ProjectAlphaAsync()
    {
        if (!_projectionDirty) return;
        try
        {
            await _projector.SyncAsync(Network, _sink);
            _projectionDirty = false;
        }
        catch (Exception e) when (e is WriterBusyException or WriterUnavailableException) { /* писатель занят: повторим на следующем круге */ }
        catch (ChangeSetRejectedException e)
        {
            // рабочая память могла отстать от хранилища (правило только что отключили): повторим после новых событий
            if (++_projectionFailures >= 3) { _projectionDirty = false; Problems.Add("проекция альфа-сети: " + e.Message); }
        }
    }

    // ------------------------------------------------------------------ обработка событий

    private static readonly string[] AgentKinds = ["agent", "rule", "scope"];
    private const int ReadLimit = 10000;

    /// <summary>Прочитать новые события outbox и обработать их по commit_seq: рабочая память, затем сеть.
    /// Возвращает число обработанных ChangeSet.</summary>
    public async Task<int> ProcessEventsAsync()
    {
        if (!_initialized) await InitializeAsync();
        var processed = 0;
        for (var more = true; more;)
        {
            var events = await _reader.ReadEventsAfterCommitAsync(_lastSeq, ReadLimit);
            var groups = events.GroupBy(e => e.CommitSeq).OrderBy(g => g.Key).Select(g => (Seq: g.Key, Events: (IReadOnlyList<OutboxEvent>)g.ToList())).ToList();
            more = events.Count == ReadLimit;
            if (more)
            {
                // хвост мог не поместиться в лимит: последний ChangeSet дочитывается целиком, остальное — следующим кругом
                var last = groups[^1].Seq;
                groups[^1] = (last, await _reader.ReadEventsOfCommitAsync(last));
            }
            foreach (var (seq, group) in groups)
            {
                var change = Memory.Apply(seq, group);
                var delta = Network.Apply(change);
                await ApplyDeltaAsync(delta, seq, change.ChangeSetId, change.CascadeDepth);
                _lastSeq = seq;
                if (change.SystemKinds.Overlaps(AgentKinds)) await SyncAgentsAsync(seq, change.ChangeSetId, change.CascadeDepth);
            }
            processed += groups.Count;
        }
        if (_lastSeq != _savedSeq)
        {
            await _state.AdvanceAsync(_lastSeq, [], []);
            _savedSeq = _lastSeq;
        }
        await ProjectAlphaAsync();
        return processed;
    }

    /// <summary>Перенести изменение активных совпадений в повестку и в rule_activations (рефракция).
    /// Курсор и рефракция пишутся одной транзакцией (раздел 11).</summary>
    private async Task ApplyDeltaAsync(NetworkDelta delta, long seq, Guid? csId, int depth)
    {
        var upserts = new List<ActivationRow>();
        var cleared = new List<(string, string)>();
        foreach (var m in delta.Retracted)
        {
            Agenda.Retract(m.RuleId, m.Key);
            if (_known.Remove((m.RuleId, m.Key))) cleared.Add((m.RuleId, m.Key)); // пропало и появится снова — сработает снова
        }
        foreach (var m in delta.Activated)
        {
            if (!_known.Add((m.RuleId, m.Key)) || !Network.Rules.TryGetValue(m.RuleId, out var rule)) continue;
            Agenda.Add(new Activation(rule, m, seq, csId, depth));
            upserts.Add(new ActivationRow(m.RuleId, m.Key, "pending", seq));
        }
        if (upserts.Count == 0 && cleared.Count == 0) return;
        await _state.AdvanceAsync(seq, upserts, cleared);
        _savedSeq = Math.Max(_savedSeq, seq);
    }

    /// <summary>Забрать всю повестку разом. Только для тестов сопоставления: среда берёт активации по одной.</summary>
    public List<Activation> TakeReady() => Agenda.Take();

    /// <summary>Один шаг цикла «распознать — выполнить»: применить события, исполнить одну активацию.</summary>
    /// <returns>Events — сколько ChangeSet обработано; Activation — что исполнялось (null — готовых активаций не было);
    /// Outcome — чем закончилось исполнение</returns>
    public async Task<(int Events, Activation? Activation, ExecOutcome Outcome)> StepAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref _busy, 1);
        try
        {
            var n = await ProcessEventsAsync();
            var a = Agenda.TakeNext(DateTime.UtcNow);
            if (a is null) return (n, null, ExecOutcome.Done);
            return (n, a, await Executor.ExecuteAsync(a, ct));
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>Крутить цикл, пока среда не успокоится (нет новых событий и повестка пуста).
    /// Возвращает число исполненных активаций (повторы одной активации не считаются).</summary>
    public async Task<int> RunToQuiescenceAsync(int maxSteps = 100_000)
    {
        var executed = 0;
        for (var step = 0; step < maxSteps; step++)
        {
            var (n, a, outcome) = await StepAsync();
            if (a is not null) { if (outcome == ExecOutcome.Done) executed++; continue; }
            if (n > 0) continue;
            if (Agenda.NextReadyAt is not { } at) return executed;
            var wait = at - DateTime.UtcNow;                      // есть отложенные активации: ждём, пока придёт их время
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }
        throw new InvalidOperationException($"среда не успокоилась за {maxSteps} шагов (зацикливание правил?)");
    }

    /// <summary>Для тестов: пересчитать активные совпадения эталонным перебором по снимку хранилища
    /// на последнем обработанном commit_seq (без рабочей памяти и без сети).</summary>
    public async Task<Dictionary<string, HashSet<string>>> ReferenceMatchesAsync()
    {
        var snap = await _reader.SnapshotAsync(_lastSeq == 0 ? AsOf.Latest : AsOf.Seq(_lastSeq));
        return await FullMatcher.ComputeAsync(snap, Network.Rules.Values.Select(r =>
            new ReferenceRule(r.Id, r.Def, r.View.Scope?.Roots ?? [], r.Agent.System)));
    }
}
