using System.Text.Json;
using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>Что изменил один ChangeSet — в терминах, нужных сети правил.</summary>
public sealed class CommitChange
{
    public long CommitSeq { get; init; }
    public Guid? ChangeSetId { get; set; }
    public int CascadeDepth { get; init; }
    /// <summary>Элементы, которые появились, были отключены или восстановлены.</summary>
    public HashSet<string> Status { get; } = new();
    /// <summary>Элемент → имена изменившихся атрибутов.</summary>
    public Dictionary<string, HashSet<string>> Attrs { get; } = new();
    /// <summary>Рёбра, получившие концы (создание ребра).</summary>
    public List<string> NewEdges { get; } = new();
    public List<(string Parent, string Child)> NewInclusions { get; } = new();
    /// <summary>Системные виды (kind) элементов, которых коснулся ChangeSet: по ним среда решает, изменились ли агенты.</summary>
    public HashSet<string> SystemKinds { get; } = new();

    public IEnumerable<string> Touched => Status.Concat(Attrs.Keys).Distinct();
}

/// <summary>
/// Рабочая память среды агентов: копия метаграфа в памяти процесса (вариант B проверки).
/// Загружается один раз при старте со снимка хранилища и дальше обновляется только событиями outbox по порядку
/// commit_seq. Сопоставление шаблонов и подстановка значений в консеквент читают её, а не PostgreSQL:
/// шаг обхода — обращение к словарю, а не запрос. От хранилища среде нужны три вещи: выгрузка графа при старте,
/// лента изменений по порядку и атомарная запись ChangeSet.
/// Хранит и отключённые элементы (их можно восстановить), запросы возвращают то же, что снимок хранилища.
/// Не потокобезопасна: её читает и меняет единственный цикл среды.
/// </summary>
public sealed class WorkingMemory : IGraphSnapshot
{
    public const string KindAttr = "kind";

    private sealed class Node
    {
        public required ElementInfo Info;
        public required Dictionary<string, Value> Attrs;
        public required HashSet<string> Sys;
        public string? Source, Target;
        public List<string>? Incident;
        public HashSet<string>? Children, Parents;
    }

    private readonly Dictionary<string, Node> _nodes = new();
    private readonly Dictionary<string, HashSet<string>> _byKind = new();
    private static readonly IReadOnlyList<string> NoIds = [];

    public int Count => _nodes.Count;

    // ------------------------------------------------------------------ чтение (синхронное, для сети правил)

    public ElementInfo? Get(string id) => _nodes.TryGetValue(id, out var n) ? n.Info : null;
    public bool IsActive(string id) => _nodes.TryGetValue(id, out var n) && n.Info.Active;
    public IEnumerable<ElementInfo> Elements => _nodes.Values.Select(n => n.Info);

    /// <summary>Концы ребра (и для отключённого тоже); null — не ребро или концы ещё не известны.</summary>
    public EdgeInfo? Edge(string edgeId) =>
        _nodes.TryGetValue(edgeId, out var n) && n.Source is not null && n.Target is not null ? new EdgeInfo(edgeId, n.Source, n.Target) : null;

    /// <summary>Все рёбра вершины, включая отключённые. Активность проверяет вызывающий (по альфа-памяти).</summary>
    public IReadOnlyList<string> IncidentEdges(string id) => _nodes.TryGetValue(id, out var n) && n.Incident is not null ? n.Incident : NoIds;
    public int Degree(string id) => _nodes.TryGetValue(id, out var n) ? n.Incident?.Count ?? 0 : 0;

    public IReadOnlyCollection<string> Children(string id) => _nodes.TryGetValue(id, out var n) && n.Children is not null ? n.Children : NoIds;
    public IReadOnlyCollection<string> Parents(string id) => _nodes.TryGetValue(id, out var n) && n.Parents is not null ? n.Parents : NoIds;
    public bool Includes(string parent, string child) => _nodes.TryGetValue(parent, out var n) && n.Children is not null && n.Children.Contains(child);

    /// <summary>Элементы с системным атрибутом kind = <paramref name="kind"/> (включая отключённые).</summary>
    public IReadOnlyCollection<string> ByKind(string kind) => _byKind.TryGetValue(kind, out var s) ? s : NoIds;

    /// <summary>Системный элемент — у него есть системный атрибут kind (агент, правило, шаблон, узел альфа-сети и т. д.).</summary>
    public static bool IsSystem(ElementInfo e) => e.SystemAttrs.Contains(KindAttr);
    public static string? SystemKind(ElementInfo e) => IsSystem(e) ? e.Get(KindAttr)?.Text : null;

    // ------------------------------------------------------------------ загрузка

    /// <summary>Полная загрузка графа со снимка хранилища (старт процесса, пересинхронизация).</summary>
    public async Task LoadAsync(IGraphSnapshot snap)
    {
        _nodes.Clear();
        _byKind.Clear();
        foreach (var e in await snap.ListElementsAsync())
        {
            var attrs = new Dictionary<string, Value>(e.Attrs);
            var sys = new HashSet<string>(e.SystemAttrs);
            _nodes[e.Id] = new Node { Attrs = attrs, Sys = sys, Info = new ElementInfo(e.Id, e.Kind, e.Active, attrs, sys) };
            if (sys.Contains(KindAttr) && attrs.TryGetValue(KindAttr, out var k) && k.Text is not null) KindSet(k.Text).Add(e.Id);
        }
        foreach (var e in await snap.ListEdgesAsync(includeDisabled: true))
        {
            SetEndpoint(e.EdgeId, e.SourceId, source: true);
            SetEndpoint(e.EdgeId, e.TargetId, source: false);
        }
        foreach (var (p, c) in await snap.ListInclusionsAsync(includeDisabled: true)) AddInclusion(p, c);
    }

    private HashSet<string> KindSet(string kind) => _byKind.TryGetValue(kind, out var s) ? s : _byKind[kind] = new();

    private void SetEndpoint(string edgeId, string vertexId, bool source)
    {
        if (!_nodes.TryGetValue(edgeId, out var e) || !_nodes.TryGetValue(vertexId, out var v)) return;
        if (source) e.Source = vertexId; else e.Target = vertexId;
        v.Incident ??= new();
        if (!v.Incident.Contains(edgeId)) v.Incident.Add(edgeId);   // петля даёт две связи с одной вершиной
    }

    private bool AddInclusion(string parent, string child)
    {
        if (!_nodes.TryGetValue(parent, out var p) || !_nodes.TryGetValue(child, out var c)) return false;
        (c.Parents ??= new()).Add(parent);
        return (p.Children ??= new()).Add(child);
    }

    // ------------------------------------------------------------------ применение событий одного ChangeSet

    /// <summary>Применить события одного commit_seq (в порядке outbox) и вернуть, что изменилось.</summary>
    public CommitChange Apply(long commitSeq, IEnumerable<OutboxEvent> events)
    {
        CommitChange? change = null;
        var kindCheck = new HashSet<string>();
        foreach (var ev in events)
        {
            change ??= new CommitChange { CommitSeq = commitSeq, CascadeDepth = ev.CascadeDepth };
            var p = ev.Payload;
            switch (ev.EventType)
            {
                case "ElementAdded":
                {
                    var id = p.GetProperty("id").GetString()!;
                    var attrs = new Dictionary<string, Value>();
                    var sys = new HashSet<string>();
                    _nodes[id] = new Node { Attrs = attrs, Sys = sys, Info = new ElementInfo(id, p.GetProperty("kind").GetString()!, true, attrs, sys) };
                    change.Status.Add(id);
                    kindCheck.Add(id);
                    break;
                }
                case "ElementDisabled" or "ElementRestored":
                {
                    var id = p.GetProperty("id").GetString()!;
                    if (!_nodes.TryGetValue(id, out var n)) break;
                    n.Info = n.Info with { Active = ev.EventType == "ElementRestored" };
                    change.Status.Add(id);
                    kindCheck.Add(id);
                    break;
                }
                case "AttributeChanged":
                {
                    var id = p.GetProperty("element").GetString()!;
                    if (!_nodes.TryGetValue(id, out var n)) break;
                    var name = p.GetProperty("name").GetString()!;
                    var system = p.GetProperty("system").GetBoolean();
                    var value = ReadValue(p.GetProperty("new"));
                    if (system && name == KindAttr)
                    {
                        if (n.Attrs.TryGetValue(KindAttr, out var old) && old.Text is not null)
                        {
                            change.SystemKinds.Add(old.Text);
                            if (_byKind.TryGetValue(old.Text, out var set)) set.Remove(id);
                        }
                        if (value is { Text: not null }) KindSet(value.Text).Add(id);
                    }
                    if (value is null || value.Text is null) n.Attrs.Remove(name); else n.Attrs[name] = value;
                    if (system) { n.Sys.Add(name); kindCheck.Add(id); }
                    if (!change.Attrs.TryGetValue(id, out var names)) change.Attrs[id] = names = new();
                    names.Add(name);
                    break;
                }
                case "LinkAdded":
                {
                    var (id1, id2) = (p.GetProperty("id1").GetString()!, p.GetProperty("id2").GetString()!);
                    switch (p.GetProperty("linktype").GetInt32())
                    {
                        case LinkTypes.EdgeSource: SetEndpoint(id1, id2, source: true); break;
                        case LinkTypes.EdgeTarget:
                            SetEndpoint(id1, id2, source: false);
                            change.NewEdges.Add(id1);
                            kindCheck.Add(id1);
                            break;
                        case LinkTypes.IncludeInMetavertex or LinkTypes.IncludeInMetaedge:
                            if (AddInclusion(id1, id2)) change.NewInclusions.Add((id1, id2));
                            kindCheck.Add(id1);
                            kindCheck.Add(id2);
                            break;
                    }
                    break;
                }
                case "ChangeSetCommitted":
                    change.ChangeSetId = Guid.Parse(p.GetProperty("changeset_id").GetString()!);
                    break;
            }
        }
        change ??= new CommitChange { CommitSeq = commitSeq };
        foreach (var id in kindCheck)
            if (_nodes.TryGetValue(id, out var n) && SystemKind(n.Info) is { } kind) change.SystemKinds.Add(kind);
        return change;
    }

    /// <summary>Значение из полезной нагрузки события: { "Type": ..., "Text": ... } (регистр имён не важен), null — значения нет.</summary>
    private static Value? ReadValue(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        string? type = null, text = null;
        foreach (var prop in e.EnumerateObject())
        {
            if (prop.Name.Equals("type", StringComparison.OrdinalIgnoreCase)) type = prop.Value.GetString();
            else if (prop.Name.Equals("text", StringComparison.OrdinalIgnoreCase)) text = prop.Value.ValueKind == JsonValueKind.Null ? null : prop.Value.GetString();
        }
        return type is null ? null : new Value(type, text);
    }

    // ------------------------------------------------------------------ IGraphSnapshot (то же, что отдаёт снимок хранилища)

    public Task<ElementInfo?> GetElementAsync(string id) => Task.FromResult(Get(id));

    public Task<IReadOnlyList<ElementInfo>> GetElementsAsync(IReadOnlyCollection<string> ids) =>
        Task.FromResult<IReadOnlyList<ElementInfo>>(ids.Select(Get).OfType<ElementInfo>().ToList());

    public Task<IReadOnlyList<ElementInfo>> ListElementsAsync() => Task.FromResult<IReadOnlyList<ElementInfo>>(Elements.ToList());

    public Task<IReadOnlyList<EdgeInfo>> GetEdgesOfAsync(string nodeId) =>
        Task.FromResult<IReadOnlyList<EdgeInfo>>(IncidentEdges(nodeId).Where(IsActive).Select(Edge).OfType<EdgeInfo>().ToList());

    public Task<EdgeInfo?> GetEdgeAsync(string edgeId) => Task.FromResult(Edge(edgeId));

    public Task<IReadOnlyList<EdgeInfo>> ListEdgesAsync(bool includeDisabled = false) =>
        Task.FromResult<IReadOnlyList<EdgeInfo>>(_nodes.Values.Where(n => n.Source is not null && n.Target is not null && (includeDisabled || n.Info.Active))
            .Select(n => new EdgeInfo(n.Info.Id, n.Source!, n.Target!)).ToList());

    public Task<IReadOnlyList<(string Parent, string Child)>> ListInclusionsAsync(bool includeDisabled = false) =>
        Task.FromResult<IReadOnlyList<(string, string)>>(_nodes.Values.Where(n => n.Children is not null)
            .SelectMany(n => n.Children!.Select(c => (n.Info.Id, c)))
            .Where(x => includeDisabled || (IsActive(x.Item1) && IsActive(x.Item2))).ToList());

    public Task<IReadOnlyList<string>> GetChildrenAsync(string id) => Task.FromResult<IReadOnlyList<string>>(Children(id).Where(IsActive).ToList());
    public Task<IReadOnlyList<string>> GetParentsAsync(string id) => Task.FromResult<IReadOnlyList<string>>(Parents(id).Where(IsActive).ToList());

    public Task<IReadOnlyList<ElementInfo>> FindByAttrAsync(string name, Value value) =>
        Task.FromResult<IReadOnlyList<ElementInfo>>(Elements.Where(e => e.Active && e.Get(name) == value).ToList());
}
