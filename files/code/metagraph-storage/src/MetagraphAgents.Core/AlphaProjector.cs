using MetagraphAgents.Net;
using MetagraphStorage;

namespace MetagraphAgents;

/// <summary>
/// Альфа-сеть как фрагмент метаграфа (раздел 12.4, как в дипломе): структура сети записывается в хранилище
/// и видна так же, как агенты и правила.
///   корень (kind=alpha_network) ⊃ узлы (kind=alpha_node, level = view → type → attr → test) по вложенности;
///   в узел, где проверки заканчиваются, вложена альфа-память (kind=alpha_memory);
///   правило —ребро kind=uses_alpha→ альфа-память: общие проверки разных правил видны как общая память.
/// Источник истины — описания правил (def): фрагмент выводится из них и сверяется при каждом изменении правил.
/// Рабочий экземпляр сети и содержимое памятей (id элементов) живут в процессе: писать их в хранилище на каждое
/// изменение данных значило бы порождать событие на каждое событие.
/// Каждый элемент проекции несёт системный атрибут alpha_key (путь узла) — по нему проекция идемпотентна:
/// существующее не пересоздаётся, лишнее отключается, отключённое и снова нужное восстанавливается.
/// </summary>
public sealed class AlphaProjector
{
    public const string KindNetwork = "alpha_network", KindNode = "alpha_node", KindMemory = "alpha_memory", KindUses = "uses_alpha";
    public const string KeyAttr = "alpha_key";
    private const string RootKey = "alpha";
    private const int ChunkOps = 400;
    private static readonly string[] Kinds = [KindNetwork, KindNode, KindMemory, KindUses];
    public static readonly Author By = Author.System("rule-compiler");

    private sealed record Item(string Key, string? ParentKey, string Kind, Dictionary<string, Value> SystemAttrs,
        Dictionary<string, Value> Attrs, string? EdgeSource = null, string? EdgeTargetKey = null);

    private readonly Dictionary<string, (string Id, bool Active)> _known = new();
    private readonly List<string> _duplicates = new();

    public int KnownCount => _known.Count;

    /// <summary>Прочитать уже записанную проекцию из рабочей памяти (старт процесса).</summary>
    public void Load(WorkingMemory wm)
    {
        _known.Clear();
        _duplicates.Clear();
        foreach (var kind in Kinds)
            foreach (var id in wm.ByKind(kind))
            {
                if (wm.Get(id) is not { } e || e.Get(KeyAttr)?.Text is not { } key) continue;
                if (!_known.TryGetValue(key, out var have)) _known[key] = (id, e.Active);
                else if (!have.Active && e.Active) _known[key] = (id, true);
                else if (e.Active) _duplicates.Add(id);       // два активных элемента на один узел: лишний отключается
            }
    }

    /// <summary>Привести фрагмент в хранилище в соответствие с сетью. Возвращает число записанных операций.</summary>
    public async Task<int> SyncAsync(RuleNetwork network, IChangeSetSink sink)
    {
        var desired = Desired(network);
        var keys = desired.Select(d => d.Key).ToHashSet();
        var ops = new List<Operation>();
        var created = new Dictionary<string, string>();        // псевдоним → ключ
        var aliasOf = new Dictionary<string, string>();        // ключ → псевдоним (в пределах одного ChangeSet)
        var restored = new List<string>();
        var disabled = new List<string>();
        var total = 0;

        string Ref(string key) => _known.TryGetValue(key, out var k) ? k.Id : aliasOf.TryGetValue(key, out var a) ? a
            : throw new InvalidOperationException($"проекция альфа-сети: нет элемента для {key}");

        async Task FlushAsync()
        {
            if (ops.Count == 0) return;
            var res = await sink.SubmitAsync(new ChangeSet { Author = By, Ops = ops.ToList(), Source = "agents-env", Reason = "проекция альфа-сети" });
            foreach (var (alias, key) in created) _known[key] = (res.Created[alias], true);
            foreach (var key in restored) _known[key] = (_known[key].Id, true);
            foreach (var key in disabled) _known[key] = (_known[key].Id, false);
            total += ops.Count;
            ops.Clear(); created.Clear(); aliasOf.Clear(); restored.Clear(); disabled.Clear();
        }

        foreach (var item in desired)
        {
            if (_known.TryGetValue(item.Key, out var have))
            {
                if (have.Active) continue;
                ops.Add(new Restore { Element = have.Id });
                restored.Add(item.Key);
            }
            else
            {
                var alias = $"$a{created.Count}";
                var sys = new Dictionary<string, Value>(item.SystemAttrs) { ["kind"] = item.Kind, [KeyAttr] = item.Key };
                if (item.EdgeSource is not null)
                    ops.Add(new CreateEdge { Alias = alias, Source = item.EdgeSource, Target = Ref(item.EdgeTargetKey!), SystemAttrs = sys, Attrs = item.Attrs });
                else
                {
                    ops.Add(new CreateElement { Alias = alias, SystemAttrs = sys, Attrs = item.Attrs });
                    if (item.ParentKey is not null) ops.Add(new Include { Parent = Ref(item.ParentKey), Child = alias });
                }
                created[alias] = item.Key;
                aliasOf[item.Key] = alias;
            }
            if (ops.Count >= ChunkOps) await FlushAsync();
        }
        foreach (var (key, have) in _known.ToList())
        {
            if (!have.Active || keys.Contains(key)) continue;
            ops.Add(new Disable { Element = have.Id });
            disabled.Add(key);
            if (ops.Count >= ChunkOps) await FlushAsync();
        }
        foreach (var id in _duplicates) ops.Add(new Disable { Element = id });
        await FlushAsync();
        _duplicates.Clear();
        return total;
    }

    /// <summary>Желаемый состав фрагмента: родители раньше потомков, рёбра «правило → память» в конце.</summary>
    private static List<Item> Desired(RuleNetwork network)
    {
        var items = new List<Item>();
        var edges = new List<Item>();
        if (network.Alpha.Memories.Count == 0) return items;      // правил нет — сети нет
        items.Add(new Item(RootKey, null, KindNetwork, new(), new() { ["name"] = "Альфа-сеть" }));
        var stack = new Stack<AlphaNode>(network.Alpha.ViewNodes.OrderByDescending(n => n.Path, StringComparer.Ordinal));
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            var sys = new Dictionary<string, Value> { ["level"] = n.Level };
            string name;
            switch (n.Level)
            {
                case AlphaNode.LevelView:
                    sys["sees_system"] = n.View!.System;
                    if (n.View.Scope is { } scope) sys["scope"] = scope.Key;
                    name = "видимость: " + (n.View.Scope is null ? "весь граф" : "область агента") + (n.View.System ? ", с системными элементами" : "");
                    break;
                case AlphaNode.LevelType:
                    sys["element_kind"] = n.ElementKind!;
                    if (n.TypeName is not null) sys["type_name_required"] = n.TypeName;
                    name = $"{n.ElementKind}: {n.TypeName ?? "любой тип"}";
                    break;
                case AlphaNode.LevelAttr:
                    sys["attr"] = n.Attr!;
                    name = "атрибут " + n.Attr;
                    break;
                default:
                    sys["attr"] = n.Attr!;
                    sys["op"] = n.Cond!.Op;
                    if (n.Cond.Value is { IsNull: false } v) sys["value"] = v;
                    name = $"{n.Attr} {n.Cond.Op} {n.Cond.Value?.Text}".TrimEnd();
                    break;
            }
            items.Add(new Item(n.Path, n.Parent?.Path ?? RootKey, KindNode, sys, new() { ["name"] = name }));
            if (n.Memory is { } mem)
            {
                var memKey = "mem:" + n.Path;
                items.Add(new Item(memKey, n.Path, KindMemory, new(), new() { ["name"] = "память: " + mem.Spec.Key }));
                foreach (var rid in mem.RuleIds.OrderBy(r => r, StringComparer.Ordinal))
                    edges.Add(new Item($"uses:{rid}>{n.Path}", null, KindUses, new(), new(), EdgeSource: rid, EdgeTargetKey: memKey));
            }
            foreach (var c in n.Children.Values.OrderByDescending(c => c.Path, StringComparer.Ordinal)) stack.Push(c);
        }
        items.AddRange(edges);
        return items;
    }
}
