using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>Что изменилось в множестве активных совпадений (после учёта not).</summary>
public sealed record NetworkDelta(IReadOnlyList<Match> Activated, IReadOnlyList<Match> Retracted)
{
    public static NetworkDelta Empty => new([], []);
}

/// <summary>
/// Сеть правил (раздел 12.4): альфа-сеть + соединение «от изменения» вместо бета-памяти (TREAT, а не Rete:
/// частичные совпадения не хранятся). Хранит положительные совпадения и отметку, заблокировано ли каждое условием not.
/// Работает по рабочей памяти процесса и пересчитывает только то, чего коснулось изменение:
///   • совпадения, опиравшиеся на изменившийся элемент, снимаются и ищутся от него заново;
///   • совпадение, потерявшее опору, перепроверяется на тех же элементах (параллельные рёбра);
///   • not перепроверяется только у новых совпадений, у тех, чей блокирующий элемент изменился,
///     и у тех, до которых дотягивается новый элемент not-блока.
/// Состояние соответствует последнему применённому commit_seq. Однопоточная: её вызывает единственный цикл среды.
/// </summary>
public sealed class RuleNetwork(WorkingMemory wm)
{
    private sealed class Entry
    {
        public required Match Match;
        public IReadOnlySet<string>? Blockers;
    }

    private sealed class Batch
    {
        /// <summary>Каким совпадение было до пакета: активное совпадение или null.</summary>
        public Dictionary<(string Rule, string Key), Match?> Before = new();
        public List<Entry> Fresh = new();
        public HashSet<(string Rule, string Key)> Reblock = new();
    }

    private readonly Dictionary<string, CompiledRule> _rules = new();
    private readonly Dictionary<string, Dictionary<string, Entry>> _positive = new();
    private readonly Dictionary<string, Dictionary<string, Match>> _active = new();
    private readonly Dictionary<string, HashSet<(string Rule, string Key)>> _bySupport = new(), _byBlocker = new();
    private readonly Dictionary<string, ScopeSet> _scopes = new();
    private readonly Dictionary<string, AlphaView> _views = new();
    private List<CompiledRule> _includeRules = new();

    public WorkingMemory Memory => wm;
    public AlphaNetwork Alpha { get; } = new();
    public NetworkMetrics Metrics { get; } = new();
    public IReadOnlyDictionary<string, CompiledRule> Rules => _rules;
    public IReadOnlyCollection<ScopeSet> Scopes => _scopes.Values;

    public IReadOnlyDictionary<string, Match> ActiveMatches(string ruleId) =>
        _active.TryGetValue(ruleId, out var d) ? d : new Dictionary<string, Match>();

    public IEnumerable<Match> AllActive() => _active.Values.SelectMany(d => d.Values);
    public int PositiveCount => _positive.Values.Sum(d => d.Count);

    // ------------------------------------------------------------------ правила

    /// <summary>Сбросить сеть (перед полной загрузкой рабочей памяти).</summary>
    public void Reset()
    {
        _rules.Clear(); _positive.Clear(); _active.Clear(); _bySupport.Clear(); _byBlocker.Clear();
        _scopes.Clear(); _views.Clear(); _includeRules = new();
        Alpha.Clear();
        Refresh();
    }

    /// <summary>Добавить правило (и его альфа-узлы). Память и совпадения заполняет FillNew — один раз на все новые правила.</summary>
    public CompiledRule Compile(string ruleId, string agentId, Rules.AgentDef agent, Rules.RuleDef def, int order, IReadOnlyList<string>? scope = null)
    {
        var rule = CompiledRule.Compile(ruleId, agentId, agent, def, order, Alpha, ViewFor(agent.System, scope ?? []));
        _rules[ruleId] = rule;
        _positive[ruleId] = new();
        _active[ruleId] = new();
        Refresh();
        return rule;
    }

    private AlphaView ViewFor(bool system, IReadOnlyList<string> scope)
    {
        var scopeKey = scope.Count == 0 ? null : ScopeSet.KeyOf(scope);
        var key = AlphaView.KeyOf(system, scopeKey);
        if (_views.TryGetValue(key, out var view)) return view;
        ScopeSet? set = null;
        if (scopeKey is not null && !_scopes.TryGetValue(scopeKey, out set))
        {
            _scopes[scopeKey] = set = new ScopeSet(scope, wm);
            set.Recompute();
        }
        return _views[key] = new AlphaView(system, set);
    }

    private void Refresh()
    {
        Metrics.TotalRules = _rules.Count;
        Metrics.AlphaNodes = Alpha.NodeCount;
        Metrics.AlphaMemories = Alpha.Memories.Count;
        _includeRules = _rules.Values.Where(r => r.Positive.HasInclude || r.Negatives.Any(n => n.HasInclude)).ToList();
    }

    /// <summary>Новые правила (старт или добавление во время работы; у Доренбоса — «добавление продукции»):
    /// общие узлы переиспользуются, новые памяти заполняются одним проходом по рабочей памяти,
    /// полный прогон идёт только по новым правилам.</summary>
    public NetworkDelta FillNew(IReadOnlyCollection<CompiledRule> rules)
    {
        if (Alpha.HasUnfilled) Alpha.Fill(wm.Elements);
        var matcher = new Matcher(wm, Metrics);
        var batch = new Batch();
        foreach (var rule in rules)
        {
            if (!rule.IsActive) continue;
            foreach (var m in matcher.FindAll(rule)) Add(batch, m);
        }
        return Finish(batch, matcher);
    }

    public NetworkDelta RemoveRule(string ruleId)
    {
        if (!_rules.Remove(ruleId)) return NetworkDelta.Empty;
        var retracted = _active.GetValueOrDefault(ruleId)?.Values.ToList() ?? [];
        foreach (var e in _positive.GetValueOrDefault(ruleId)?.Values.ToList() ?? [])
        {
            Unindex(_bySupport, e.Match.Support, e.Match);
            if (e.Blockers is not null) Unindex(_byBlocker, e.Blockers, e.Match);
        }
        _positive.Remove(ruleId);
        _active.Remove(ruleId);
        Alpha.Release(ruleId);
        foreach (var key in _views.Keys.Where(k => _rules.Values.All(r => r.View.Key != k)).ToList()) _views.Remove(key);
        foreach (var key in _scopes.Keys.Where(k => _views.Values.All(v => v.Scope?.Key != k)).ToList()) _scopes.Remove(key);
        Refresh();
        return new NetworkDelta([], retracted);
    }

    // ------------------------------------------------------------------ изменение

    /// <summary>Обработать изменения одного commit_seq (рабочая память уже обновлена этими событиями).</summary>
    public NetworkDelta Apply(CommitChange change)
    {
        Metrics.Batches++;
        var visitedBefore = Alpha.NodesVisited;
        var touched = new HashSet<string>(change.Status);
        touched.UnionWith(change.Attrs.Keys);
        // область агента: кто вошёл или вышел — у тех (и у их рёбер) меняется видимость
        foreach (var scope in _scopes.Values)
            foreach (var id in scope.Update(change))
            {
                touched.Add(id);
                touched.UnionWith(wm.IncidentEdges(id));
            }
        Metrics.TouchedElements += touched.Count;

        // 1. Альфа-сеть: только затронутые элементы. Правило затронуто, если элемент вошёл в его память или
        //    вышел из неё, либо изменился атрибут, который читают условия join этого правила.
        var work = new List<(CompiledRule Rule, string Id)>();
        foreach (var id in touched)
        {
            var (changes, now) = Alpha.Update(id, wm.Get(id));
            change.Attrs.TryGetValue(id, out var attrs);
            if (changes.Count == 0 && (attrs is null || now.Count == 0)) continue;
            var rules = new HashSet<string>();
            foreach (var c in changes) rules.UnionWith(c.Memory.RuleIds);
            if (attrs is not null)
                foreach (var m in now)
                    foreach (var rid in m.RuleIds)
                        if (!rules.Contains(rid) && _rules.TryGetValue(rid, out var r) && r.JoinAttrs.Overlaps(attrs)) rules.Add(rid);
            foreach (var rid in rules)
                if (_rules.TryGetValue(rid, out var rule)) work.Add((rule, id));
        }
        Metrics.AlphaNodesVisited += Alpha.NodesVisited - visitedBefore;
        Metrics.AffectedRules += work.Select(w => w.Rule.Id).Distinct().Count();

        var matcher = new Matcher(wm, Metrics);
        var batch = new Batch();

        // 2. Совпадения, опиравшиеся на изменившийся элемент, снимаются; блокировки, опиравшиеся на него, — на перепроверку.
        var lost = new List<Match>();
        foreach (var (rule, id) in work)
        {
            if (_bySupport.TryGetValue(id, out var set))
                foreach (var (r, k) in set.Where(x => x.Rule == rule.Id).ToList())
                {
                    lost.Add(_positive[r][k].Match);
                    Remove(batch, r, k);
                }
            if (_byBlocker.TryGetValue(id, out var blocked))
                foreach (var x in blocked) if (x.Rule == rule.Id) batch.Reblock.Add(x);
        }

        // 3. Соединение от изменения: новые совпадения с участием элемента и совпадения, которые он может заблокировать.
        foreach (var (rule, id) in work)
        {
            var now = Alpha.MembershipOf(id);
            if (now.Overlaps(rule.PositiveMemories))
            {
                if (!rule.IsActive) Metrics.RuleSkippedInactive++;
                else foreach (var m in matcher.FindSeeded(rule, id)) Add(batch, m);
            }
            if (rule.Negatives.Count > 0 && now.Overlaps(rule.NegativeMemories))
                foreach (var outer in matcher.NegSeeds(rule, id)) MarkCandidates(batch, rule, outer);
        }

        // 4. Новая вложенность закрывает связи include: и в шаблоне, и внутри not.
        if (change.NewInclusions.Count > 0)
            foreach (var rule in _includeRules)
                foreach (var (p, c) in change.NewInclusions)
                {
                    if (rule.Positive.HasInclude && rule.IsActive)
                        foreach (var m in matcher.FindByInclusion(rule, p, c)) Add(batch, m);
                    foreach (var outer in matcher.NegSeedsByInclusion(rule, p, c)) MarkCandidates(batch, rule, outer);
                }

        // 5. Снятые совпадения, которые поиск от изменения не вернул, перепроверяются на тех же элементах:
        //    совпадение могло держаться на другом параллельном ребре.
        foreach (var m in lost)
            if (_rules.TryGetValue(m.RuleId, out var rule) && !_positive[m.RuleId].ContainsKey(m.Key) && matcher.Verify(rule, m) is { } again)
                Add(batch, again);

        return Finish(batch, matcher);
    }

    private void MarkCandidates(Batch batch, CompiledRule rule, Dictionary<string, string> outer)
    {
        HashSet<(string Rule, string Key)>? smallest = null;
        foreach (var id in outer.Values)
        {
            if (!_bySupport.TryGetValue(id, out var set)) return;       // на этот элемент не опирается ни одно совпадение
            if (smallest is null || set.Count < smallest.Count) smallest = set;
        }
        IEnumerable<(string Rule, string Key)> candidates = smallest ?? _positive[rule.Id].Keys.Select(k => (rule.Id, k));
        foreach (var (r, k) in candidates)
        {
            if (r != rule.Id) continue;
            var vars = _positive[r][k].Match.Vars;
            if (outer.All(kv => vars.TryGetValue(kv.Key, out var v) && v == kv.Value)) batch.Reblock.Add((r, k));
        }
    }

    // ------------------------------------------------------------------ учёт совпадений

    private void Touch(Batch batch, string rule, string key)
    {
        if (!batch.Before.ContainsKey((rule, key))) batch.Before[(rule, key)] = _active[rule].GetValueOrDefault(key);
    }

    private void Add(Batch batch, Match m)
    {
        var pm = _positive[m.RuleId];
        if (pm.ContainsKey(m.Key)) return;                  // уже известно (найдено от другого элемента)
        Touch(batch, m.RuleId, m.Key);
        var e = new Entry { Match = m };
        pm[m.Key] = e;
        Index(_bySupport, m.Support, m);
        batch.Fresh.Add(e);
    }

    private void Remove(Batch batch, string rule, string key)
    {
        var e = _positive[rule][key];
        Touch(batch, rule, key);
        Unindex(_bySupport, e.Match.Support, e.Match);
        if (e.Blockers is not null) Unindex(_byBlocker, e.Blockers, e.Match);
        _positive[rule].Remove(key);
        _active[rule].Remove(key);
    }

    private void SetBlockers(Entry e, IReadOnlySet<string>? blockers)
    {
        if (e.Blockers is not null) Unindex(_byBlocker, e.Blockers, e.Match);
        e.Blockers = blockers;
        if (blockers is null) _active[e.Match.RuleId][e.Match.Key] = e.Match;
        else
        {
            Index(_byBlocker, blockers, e.Match);
            _active[e.Match.RuleId].Remove(e.Match.Key);
        }
    }

    private NetworkDelta Finish(Batch batch, Matcher matcher)
    {
        var fresh = new HashSet<Entry>();
        foreach (var e in batch.Fresh)
        {
            // запись могла быть снята позже в том же пакете
            if (!_positive.TryGetValue(e.Match.RuleId, out var pm) || !pm.TryGetValue(e.Match.Key, out var cur) || cur != e) continue;
            fresh.Add(e);
            var rule = _rules[e.Match.RuleId];
            SetBlockers(e, rule.Negatives.Count == 0 ? null : matcher.FindBlocker(rule, e.Match));
        }
        foreach (var (r, k) in batch.Reblock)
        {
            if (!_positive.TryGetValue(r, out var pm) || !pm.TryGetValue(k, out var e) || fresh.Contains(e)) continue;
            Touch(batch, r, k);
            SetBlockers(e, matcher.FindBlocker(_rules[r], e.Match));
        }
        var activated = new List<Match>();
        var retracted = new List<Match>();
        foreach (var ((r, k), before) in batch.Before)
        {
            var now = _active.TryGetValue(r, out var am) ? am.GetValueOrDefault(k) : null;
            if (before is not null && now is null) retracted.Add(before);
            else if (before is null && now is not null) activated.Add(now);
        }
        return new NetworkDelta(activated, retracted);
    }

    private static void Index(Dictionary<string, HashSet<(string, string)>> index, IEnumerable<string> ids, Match m)
    {
        foreach (var id in ids)
        {
            if (!index.TryGetValue(id, out var set)) index[id] = set = new();
            set.Add((m.RuleId, m.Key));
        }
    }

    private static void Unindex(Dictionary<string, HashSet<(string, string)>> index, IEnumerable<string> ids, Match m)
    {
        foreach (var id in ids)
            if (index.TryGetValue(id, out var set)) { set.Remove((m.RuleId, m.Key)); if (set.Count == 0) index.Remove(id); }
    }
}
