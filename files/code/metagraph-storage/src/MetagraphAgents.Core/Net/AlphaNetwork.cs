using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>
/// Область агента (ребро e4 «агент → метаграф» из лекции): корневые метавершины и всё, что в них вложено.
/// Вершина входит в область, если она корень или достижима от активного корня по вложенности через активные
/// контейнеры. Ребро входит, если вложено само или оба его конца в области.
/// Состав поддерживается по событиям: вложение добавляет поддерево, отключение или восстановление контейнера
/// пересчитывает область целиком.
/// </summary>
public sealed class ScopeSet(IReadOnlyList<string> roots, WorkingMemory wm)
{
    public IReadOnlyList<string> Roots { get; } = roots.OrderBy(r => r, StringComparer.Ordinal).ToList();
    public string Key => string.Join(",", Roots);
    public HashSet<string> Members { get; private set; } = new();

    public static string KeyOf(IEnumerable<string> roots) => string.Join(",", roots.OrderBy(r => r, StringComparer.Ordinal));

    public bool Contains(ElementInfo e)
    {
        if (Members.Contains(e.Id)) return true;
        return e.Kind == AlphaSpec.Edge && wm.Edge(e.Id) is { } edge && Members.Contains(edge.SourceId) && Members.Contains(edge.TargetId);
    }

    /// <summary>Пересчитать область целиком. Возвращает элементы, чья принадлежность изменилась.</summary>
    public HashSet<string> Recompute()
    {
        var now = new HashSet<string>();
        foreach (var r in Roots)
            if (wm.Get(r) is not null && now.Add(r) && wm.IsActive(r)) Descend(r, now, null);
        var delta = new HashSet<string>(now);
        delta.SymmetricExceptWith(Members);
        Members = now;
        return delta;
    }

    private void Descend(string from, HashSet<string> into, HashSet<string>? added)
    {
        var queue = new Queue<string>();
        queue.Enqueue(from);
        while (queue.Count > 0)
            foreach (var c in wm.Children(queue.Dequeue()))
            {
                if (!into.Add(c)) continue;
                added?.Add(c);
                if (wm.IsActive(c)) queue.Enqueue(c);
            }
    }

    /// <summary>Учесть изменения одного ChangeSet. Возвращает элементы, чья принадлежность области изменилась.</summary>
    public HashSet<string> Update(CommitChange change)
    {
        foreach (var id in change.Status)
            if (Roots.Contains(id) || (Members.Contains(id) && wm.Children(id).Count > 0)) return Recompute();
        var added = new HashSet<string>();
        foreach (var (p, c) in change.NewInclusions)
        {
            if (!Members.Contains(p) || !wm.IsActive(p) || !Members.Add(c)) continue;
            added.Add(c);
            if (wm.IsActive(c)) Descend(c, Members, added);
        }
        return added;
    }
}

/// <summary>
/// Что видит правило: область агента и то, видны ли ему системные элементы. Первый уровень альфа-сети.
/// По умолчанию системные элементы (с системным атрибутом kind: агенты, правила, шаблоны, узлы альфа-сети)
/// в сопоставлении не участвуют; агент с "system": true их видит, но менять напрямую всё равно не может.
/// </summary>
public sealed class AlphaView(bool system, ScopeSet? scope)
{
    public static AlphaView Default { get; } = new(false, null);
    public bool System { get; } = system;
    public ScopeSet? Scope { get; } = scope;
    public string Key => KeyOf(System, Scope?.Key);
    public static string KeyOf(bool system, string? scopeKey) => (system ? "sys" : "usr") + (scopeKey is null ? "" : ":" + scopeKey);

    public bool Admits(ElementInfo e) => (System || !WorkingMemory.IsSystem(e)) && (Scope is null || Scope.Contains(e));
}

/// <summary>Спецификация альфа-памяти: какие элементы в неё попадают (раздел 12.4).</summary>
public sealed record AlphaSpec(AlphaView View, string Kind, string? TypeName, IReadOnlyList<Cond> Conds)
{
    public const string Vertex = "vertex", Edge = "edge";

    public string Key => $"{View.Key}|{Kind}|{TypeName ?? "*"}|" + string.Join("&", Sorted().Select(c => $"{c.Attr} {c.Op} {c.Value}"));
    public IEnumerable<Cond> Sorted() => Conds.OrderBy(c => c.Attr, StringComparer.Ordinal).ThenBy(c => c.Op, StringComparer.Ordinal)
        .ThenBy(c => c.Value?.ToString(), StringComparer.Ordinal);

    public static AlphaSpec For(NodeVar n, AlphaView view) => new(view, Vertex, n.TypeName, n.Where);
    public static AlphaSpec For(LinkVar l, AlphaView view) => new(view, Edge, l.EdgeTypeName, l.Where);
}

/// <summary>Альфа-память: множество id элементов, которые сейчас проходят проверки ветки. Отключённые не входят.</summary>
public sealed class AlphaMemory(AlphaSpec spec)
{
    public AlphaSpec Spec { get; } = spec;
    public HashSet<string> Members { get; } = new();
    /// <summary>Правила, которые используют эту память (рёбра «правило → альфа-память» из диплома).</summary>
    public HashSet<string> RuleIds { get; } = new();
    public bool Contains(string id) => Members.Contains(id);
}

public sealed record MemoryChange(AlphaMemory Memory, string ElementId, bool Entered);

/// <summary>Узел альфа-сети. Уровни: view (что видит правило) → type (вид и тип элемента) → attr → test.</summary>
public sealed class AlphaNode
{
    public const string LevelView = "view", LevelType = "type", LevelAttr = "attr", LevelTest = "test";

    public required string Level { get; init; }
    /// <summary>Ключ узла — путь от корня. Он же ключ элемента-проекции в метаграфе.</summary>
    public required string Path { get; init; }
    public AlphaNode? Parent { get; init; }
    public string LocalKey { get; init; } = "";
    public Dictionary<string, AlphaNode> Children { get; } = new();
    public AlphaMemory? Memory { get; internal set; }
    public AlphaView? View { get; init; }
    public string? ElementKind { get; init; }
    public string? TypeName { get; init; }
    public string? Attr { get; init; }
    public Cond? Cond { get; init; }
}

/// <summary>
/// Альфа-сеть: проверки по уровням «видимость → тип → атрибут → значение», общие проверки разных правил делят узлы.
/// По типу узел ищется по хеш-индексу. Рабочий экземпляр живёт в памяти процесса; его структура проецируется
/// в метаграф как фрагмент (AlphaProjector).
/// </summary>
public sealed class AlphaNetwork
{
    private readonly Dictionary<string, AlphaNode> _views = new();
    private readonly Dictionary<string, AlphaMemory> _memories = new();
    private readonly Dictionary<AlphaMemory, AlphaNode> _nodeOf = new();
    private readonly Dictionary<string, HashSet<AlphaMemory>> _membership = new();
    private static readonly IReadOnlySet<AlphaMemory> NoMemories = new HashSet<AlphaMemory>();

    public long NodesVisited { get; private set; }
    public int NodeCount { get; private set; }
    /// <summary>Появились новые памяти, которые ещё не заполнены по рабочей памяти.</summary>
    public bool HasUnfilled { get; private set; }
    public IReadOnlyCollection<AlphaMemory> Memories => _memories.Values;
    public IEnumerable<AlphaNode> ViewNodes => _views.Values;

    /// <summary>Найти или создать память для спецификации. Одинаковые проверки делят узлы.</summary>
    public AlphaMemory Register(AlphaSpec spec)
    {
        if (_memories.TryGetValue(spec.Key, out var existing)) return existing;
        var vk = spec.View.Key;
        if (!_views.TryGetValue(vk, out var cur))
        {
            _views[vk] = cur = new AlphaNode { Level = AlphaNode.LevelView, Path = "view:" + vk, LocalKey = vk, View = spec.View };
            NodeCount++;
        }
        var typeKey = $"{spec.Kind}|{spec.TypeName ?? "*"}";
        cur = Child(cur, typeKey, p => new AlphaNode
            { Level = AlphaNode.LevelType, Path = $"{p.Path}/{typeKey}", Parent = p, LocalKey = typeKey, ElementKind = spec.Kind, TypeName = spec.TypeName });
        foreach (var c in spec.Sorted())
        {
            var ak = "a:" + c.Attr;
            cur = Child(cur, ak, p => new AlphaNode { Level = AlphaNode.LevelAttr, Path = $"{p.Path}/{ak}", Parent = p, LocalKey = ak, Attr = c.Attr });
            var tk = $"t:{c.Op} {c.Value}";
            cur = Child(cur, tk, p => new AlphaNode { Level = AlphaNode.LevelTest, Path = $"{p.Path}/{tk}", Parent = p, LocalKey = tk, Attr = c.Attr, Cond = c });
        }
        var mem = new AlphaMemory(spec);
        cur.Memory = mem;
        _memories[spec.Key] = mem;
        _nodeOf[mem] = cur;
        HasUnfilled = true;
        return mem;
    }

    public AlphaNode NodeOf(AlphaMemory m) => _nodeOf[m];

    private AlphaNode Child(AlphaNode parent, string key, Func<AlphaNode, AlphaNode> create)
    {
        if (parent.Children.TryGetValue(key, out var n)) return n;
        NodeCount++;
        return parent.Children[key] = create(parent);
    }

    /// <summary>Правило удалено: памяти, которыми больше никто не пользуется, снимаются вместе с опустевшими узлами.</summary>
    public void Release(string ruleId)
    {
        foreach (var mem in _memories.Values.Where(m => m.RuleIds.Remove(ruleId) && m.RuleIds.Count == 0).ToList())
        {
            foreach (var id in mem.Members)
                if (_membership.TryGetValue(id, out var set)) { set.Remove(mem); if (set.Count == 0) _membership.Remove(id); }
            _memories.Remove(mem.Spec.Key);
            var node = _nodeOf[mem];
            _nodeOf.Remove(mem);
            node.Memory = null;
            while (node is { Memory: null, Children.Count: 0 })
            {
                NodeCount--;
                if (node.Parent is null) { _views.Remove(node.LocalKey); break; }
                node.Parent.Children.Remove(node.LocalKey);
                node = node.Parent;
            }
        }
    }

    /// <summary>Пересчитать принадлежность элемента: вошёл / вышел / не изменился. <paramref name="e"/> = null — элемента нет.</summary>
    public (List<MemoryChange> Changes, IReadOnlySet<AlphaMemory> Now) Update(string id, ElementInfo? e)
    {
        var now = new HashSet<AlphaMemory>();
        if (e is { Active: true })
        {
            var t = CondEval.TypeNameOf(e);
            foreach (var view in _views.Values)
            {
                NodesVisited++;
                if (!view.View!.Admits(e)) continue;
                if (t is not null && view.Children.TryGetValue($"{e.Kind}|{t}", out var tn)) Walk(tn, e, now);
                if (view.Children.TryGetValue($"{e.Kind}|*", out var any)) Walk(any, e, now);
            }
        }
        var before = _membership.GetValueOrDefault(id);
        var changes = new List<MemoryChange>();
        if (before is not null)
            foreach (var m in before) if (!now.Contains(m)) { m.Members.Remove(id); changes.Add(new(m, id, false)); }
        foreach (var m in now) if (before is null || !before.Contains(m)) { m.Members.Add(id); changes.Add(new(m, id, true)); }
        if (now.Count == 0) _membership.Remove(id); else _membership[id] = now;
        return (changes, now);
    }

    private void Walk(AlphaNode node, ElementInfo e, HashSet<AlphaMemory> into)
    {
        NodesVisited++;
        if (node.Memory is { } m) into.Add(m);
        foreach (var child in node.Children.Values)
        {
            if (child.Level == AlphaNode.LevelTest && !CondEval.Test(e, child.Cond!)) { NodesVisited++; continue; }
            Walk(child, e, into);
        }
    }

    /// <summary>Заполнить память по рабочей памяти: один проход по элементам на все новые памяти сразу
    /// (старт, пересинхронизация, новые правила).</summary>
    public void Fill(IEnumerable<ElementInfo> elements)
    {
        foreach (var e in elements) Update(e.Id, e);
        HasUnfilled = false;
    }

    public void Clear()
    {
        _views.Clear(); _memories.Clear(); _nodeOf.Clear(); _membership.Clear();
        NodeCount = 0; HasUnfilled = false;
    }

    public IReadOnlySet<AlphaMemory> MembershipOf(string id) => _membership.GetValueOrDefault(id) ?? NoMemories;
}
