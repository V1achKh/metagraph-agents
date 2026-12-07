using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Net;

public sealed class NetworkMetrics
{
    /// <summary>Сколько правил затронуто изменениями (раздел 12.4, метрика Доренбоса).</summary>
    public long AffectedRules, JoinChecks, RuleSkippedInactive, Batches, TouchedElements;
    /// <summary>Сколько раз перепроверялось условие not и сколько совпадений перепроверено после потери опоры.</summary>
    public long NotChecks, Verifications;
    public long AlphaNodesVisited;
    public int TotalRules, AlphaNodes, AlphaMemories;
}

/// <summary>
/// Соединение «от изменения» по рабочей памяти (раздел 12.4, производный от Rete вариант в духе TREAT):
/// изменённый элемент подставляется в свою переменную, остальные находятся обходом рёбер и вложенности
/// и проверяются по альфа-памяти. Каждый шаг — обращение к словарю в памяти процесса.
/// </summary>
public sealed class Matcher(WorkingMemory wm, NetworkMetrics metrics)
{
    private enum Mode
    {
        /// <summary>Полное совпадение положительного шаблона.</summary>
        Positive,
        /// <summary>Есть ли хоть одно решение not-блока при связанных внешних переменных.</summary>
        NegFirst,
        /// <summary>Обход not-блока от его собственного элемента: какие внешние переменные он задевает.</summary>
        NegPartial,
    }

    private sealed class State
    {
        public Dictionary<string, string> Bind = new();
        public bool[] Done = [];
        public HashSet<string> Support = new();
        public State Clone() => new() { Bind = new(Bind), Done = (bool[])Done.Clone(), Support = new(Support) };
    }

    // ---------------------------------------------------------------- положительные совпадения

    /// <summary>Все положительные совпадения правила, в которых участвует элемент <paramref name="seedId"/>
    /// (в любой роли: вершина или ребро). Условия not здесь не проверяются.</summary>
    public List<Match> FindSeeded(CompiledRule rule, string seedId)
    {
        var found = new Dictionary<string, Match>();
        var b = rule.Positive;
        foreach (var n in b.OwnNodes)
            if (b.NodeMem[n.Name].Contains(seedId)) SeedNode(rule, n.Name, seedId, found);
        for (var i = 0; i < b.Links.Count; i++)
        {
            if (b.Links[i].Kind != LinkVar.Edge || !b.LinkMem[i]!.Contains(seedId)) continue;
            if (EdgeSeed(b, i, seedId) is { } st) Search(rule, b, st, Mode.Positive, s => Collect(rule, s, found));
        }
        return found.Values.ToList();
    }

    private void SeedNode(CompiledRule rule, string var, string id, Dictionary<string, Match> found)
    {
        var st = new State { Done = new bool[rule.Positive.Links.Count] };
        st.Bind[var] = id;
        st.Support.Add(id);
        Search(rule, rule.Positive, st, Mode.Positive, s => Collect(rule, s, found));
    }

    private State? EdgeSeed(Block b, int link, string edgeId)
    {
        var l = b.Links[link];
        if (wm.Edge(edgeId) is not { } edge) return null;
        if (!b.NodeMem[l.From].Contains(edge.SourceId) || !b.NodeMem[l.To].Contains(edge.TargetId)) return null;
        if (l.From == l.To && edge.SourceId != edge.TargetId) return null;
        var st = new State { Done = new bool[b.Links.Count] };
        st.Bind[l.From] = edge.SourceId;
        st.Bind[l.To] = edge.TargetId;
        st.Done[link] = true;
        if (l.Name is not null) st.Bind[l.Name] = edgeId;
        st.Support.UnionWith([edge.SourceId, edge.TargetId, edgeId]);
        return st;
    }

    private State? IncludeSeed(Block b, int link, string parent, string child)
    {
        var l = b.Links[link];
        if (!b.NodeMem[l.From].Contains(parent) || !b.NodeMem[l.To].Contains(child)) return null;
        var st = new State { Done = new bool[b.Links.Count] };
        st.Bind[l.From] = parent;
        st.Bind[l.To] = child;
        st.Done[link] = true;
        st.Support.UnionWith([parent, child]);
        return st;
    }

    private static bool Collect(CompiledRule rule, State s, Dictionary<string, Match> found)
    {
        var key = Match.MakeKey(s.Bind);
        if (!found.ContainsKey(key)) found[key] = new Match(rule.Id, key, new Dictionary<string, string>(s.Bind), new HashSet<string>(s.Support));
        return false;
    }

    /// <summary>Полный прогон правила по текущим альфа-памятям (старт, новое правило): каждое совпадение содержит
    /// каждую переменную шаблона, поэтому достаточно искать от элементов самой маленькой памяти.</summary>
    public List<Match> FindAll(CompiledRule rule)
    {
        var found = new Dictionary<string, Match>();
        var first = rule.Positive.OwnNodes.MinBy(n => rule.Positive.NodeMem[n.Name].Members.Count)!.Name;
        foreach (var id in rule.Positive.NodeMem[first].Members.ToList()) SeedNode(rule, first, id, found);
        return found.Values.ToList();
    }

    /// <summary>Совпадения, в которых новая вложенность (родитель, потомок) закрывает связь include шаблона.</summary>
    public List<Match> FindByInclusion(CompiledRule rule, string parent, string child)
    {
        var found = new Dictionary<string, Match>();
        var b = rule.Positive;
        for (var i = 0; i < b.Links.Count; i++)
            if (b.Links[i].Kind == LinkVar.Include && IncludeSeed(b, i, parent, child) is { } st)
                Search(rule, b, st, Mode.Positive, s => Collect(rule, s, found));
        return found.Values.ToList();
    }

    /// <summary>Перепроверить совпадение, потерявшее опору (например, отключено одно из параллельных рёбер):
    /// те же элементы в тех же переменных всё ещё образуют совпадение? Возвращает его с новой опорой.</summary>
    public Match? Verify(CompiledRule rule, Match m)
    {
        metrics.Verifications++;
        var b = rule.Positive;
        foreach (var n in b.OwnNodes)
            if (!m.Vars.TryGetValue(n.Name, out var id) || !b.NodeMem[n.Name].Contains(id)) return null;
        var st = new State { Done = new bool[b.Links.Count], Bind = new(m.Vars) };
        st.Support.UnionWith(b.OwnNodes.Select(n => m.Vars[n.Name]));
        Match? res = null;
        Search(rule, b, st, Mode.Positive, s =>
        {
            if (Match.MakeKey(s.Bind) != m.Key) return false;
            res = new Match(rule.Id, m.Key, new Dictionary<string, string>(s.Bind), new HashSet<string>(s.Support));
            return true;
        });
        return res;
    }

    // ---------------------------------------------------------------- not

    /// <summary>Блокирует ли совпадение какой-нибудь not-блок. Возвращает элементы найденного блокирующего
    /// решения (по ним сеть узнаёт, когда блокировку надо перепроверить) или null, если совпадение свободно.</summary>
    public IReadOnlySet<string>? FindBlocker(CompiledRule rule, Match m)
    {
        foreach (var neg in rule.Negatives)
        {
            metrics.NotChecks++;
            var st = new State { Done = new bool[neg.Links.Count] };
            foreach (var (k, v) in m.Vars) st.Bind[k] = v;
            HashSet<string>? blocker = null;
            Search(rule, neg, st, Mode.NegFirst, s => { blocker = s.Support; return true; });
            if (blocker is not null) return blocker;
        }
        return null;
    }

    /// <summary>Элемент появился в памяти not-блока (или изменился): какие совпадения он может заблокировать?
    /// Обходит not-блок от этого элемента и возвращает привязки внешних переменных, до которых дошёл.
    /// Это оценка сверху: точную проверку потом делает FindBlocker.</summary>
    public List<Dictionary<string, string>> NegSeeds(CompiledRule rule, string seedId)
    {
        var res = new Dictionary<string, Dictionary<string, string>>();
        foreach (var neg in rule.Negatives)
        {
            foreach (var n in neg.OwnNodes)
            {
                if (!neg.NodeMem[n.Name].Contains(seedId)) continue;
                var st = new State { Done = new bool[neg.Links.Count] };
                st.Bind[n.Name] = seedId;
                Search(rule, neg, st, Mode.NegPartial, s => CollectOuter(rule, s, res));
            }
            for (var i = 0; i < neg.Links.Count; i++)
            {
                if (neg.Links[i].Kind != LinkVar.Edge || !neg.LinkMem[i]!.Contains(seedId)) continue;
                if (EdgeSeed(neg, i, seedId) is { } st) Search(rule, neg, st, Mode.NegPartial, s => CollectOuter(rule, s, res));
            }
        }
        return res.Values.ToList();
    }

    /// <summary>То же для новой вложенности, закрывающей связь include внутри not-блока.</summary>
    public List<Dictionary<string, string>> NegSeedsByInclusion(CompiledRule rule, string parent, string child)
    {
        var res = new Dictionary<string, Dictionary<string, string>>();
        foreach (var neg in rule.Negatives)
            for (var i = 0; i < neg.Links.Count; i++)
                if (neg.Links[i].Kind == LinkVar.Include && IncludeSeed(neg, i, parent, child) is { } st)
                    Search(rule, neg, st, Mode.NegPartial, s => CollectOuter(rule, s, res));
        return res.Values.ToList();
    }

    private static bool CollectOuter(CompiledRule rule, State s, Dictionary<string, Dictionary<string, string>> into)
    {
        var outer = s.Bind.Where(kv => rule.PositiveVars.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        into.TryAdd(Match.MakeKey(outer), outer);
        return false;
    }

    // ---------------------------------------------------------------- обход

    /// <returns>true — поиск остановлен обработчиком (нашли то, что искали)</returns>
    private bool Search(CompiledRule rule, Block b, State st, Mode mode, Func<State, bool> onLeaf)
    {
        metrics.JoinChecks++;
        var k = NextLink(b, st);
        if (k < 0)
        {
            // все достижимые связи проверены; в полном режиме не связанных переменных быть не может (шаблон связный)
            if (mode != Mode.NegPartial)
                foreach (var n in b.OwnNodes)
                    if (!st.Bind.ContainsKey(n.Name)) return false;
            return Accept(rule, b, st, mode) && onLeaf(st);
        }
        var l = b.Links[k];
        var hasF = st.Bind.TryGetValue(l.From, out var f);
        var hasT = st.Bind.TryGetValue(l.To, out var t);
        if (l.Kind == LinkVar.Edge)
        {
            var mem = b.LinkMem[k]!;
            IReadOnlyList<string> candidates;
            if (mode == Mode.Positive && l.Name is not null && st.Bind.TryGetValue(l.Name, out var fixedEdge)) candidates = [fixedEdge];
            else if (hasF && hasT) candidates = wm.Degree(f!) <= wm.Degree(t!) ? wm.IncidentEdges(f!) : wm.IncidentEdges(t!); // от конца с меньшей степенью
            else candidates = wm.IncidentEdges(hasF ? f! : t!);
            foreach (var edgeId in candidates)
            {
                if (!mem.Contains(edgeId) || wm.Edge(edgeId) is not { } e) continue;
                if (hasF ? e.SourceId != f : !b.NodeMem[l.From].Contains(e.SourceId)) continue;
                if (hasT ? e.TargetId != t : !b.NodeMem[l.To].Contains(e.TargetId)) continue;
                if (l.From == l.To && e.SourceId != e.TargetId) continue;
                var ns = st.Clone();
                ns.Bind[l.From] = e.SourceId;
                ns.Bind[l.To] = e.TargetId;
                ns.Done[k] = true;
                if (l.Name is not null) ns.Bind[l.Name] = e.EdgeId;
                ns.Support.UnionWith([e.SourceId, e.TargetId, e.EdgeId]);
                if (Search(rule, b, ns, mode, onLeaf)) return true;
            }
            return false;
        }
        IEnumerable<string> next;
        if (hasF && hasT) next = wm.Includes(f!, t!) ? [t!] : [];
        else if (hasF) next = wm.Children(f!).Where(c => b.NodeMem[l.To].Contains(c));
        else next = wm.Parents(t!).Where(p => b.NodeMem[l.From].Contains(p));
        foreach (var c in next)
        {
            var ns = st.Clone();
            if (!hasT) ns.Bind[l.To] = c;
            else if (!hasF) ns.Bind[l.From] = c;
            ns.Support.UnionWith([ns.Bind[l.From], ns.Bind[l.To]]);
            ns.Done[k] = true;
            if (Search(rule, b, ns, mode, onLeaf)) return true;
        }
        return false;
    }

    private static int NextLink(Block b, State st)
    {
        for (var i = 0; i < b.Links.Count; i++)
            if (!st.Done[i] && (st.Bind.ContainsKey(b.Links[i].From) || st.Bind.ContainsKey(b.Links[i].To))) return i;
        return -1;
    }

    /// <summary>Проверки join и различности на связанном совпадении.</summary>
    private bool Accept(CompiledRule rule, Block b, State st, Mode mode)
    {
        if (mode == Mode.Positive && rule.Distinct)
        {
            var ids = b.OwnNodes.Select(n => st.Bind[n.Name]).ToList();
            if (ids.Distinct().Count() != ids.Count) return false;
        }
        foreach (var j in b.Joins)
        {
            var hasL = st.Bind.TryGetValue(j.LeftVar, out var lid);
            var hasR = st.Bind.TryGetValue(j.RightVar, out var rid);
            if (!hasL || !hasR)
            {
                if (mode == Mode.NegPartial) continue;   // оценка сверху: не все переменные известны
                return false;
            }
            var l = wm.Get(lid!);
            var r = wm.Get(rid!);
            if (l is null || r is null || !CondEval.TestJoin(j, l, r)) return false;
        }
        return true;
    }
}
