using MetagraphAgents.Rules;

namespace MetagraphAgents.Net;

/// <summary>Блок шаблона с привязкой к альфа-памятям: основной шаблон или один not-блок.</summary>
public sealed class Block
{
    /// <summary>Переменные, которые блок связывает сам (в not-блоке — только новые).</summary>
    public required IReadOnlyList<NodeVar> OwnNodes { get; init; }
    public required IReadOnlyList<LinkVar> Links { get; init; }
    public required IReadOnlyList<JoinCond> Joins { get; init; }
    /// <summary>Память для каждой переменной-вершины в области видимости блока (для not — и внешние тоже).</summary>
    public required IReadOnlyDictionary<string, AlphaMemory> NodeMem { get; init; }
    /// <summary>Память ребра для каждой связи kind=edge (null для include).</summary>
    public required IReadOnlyList<AlphaMemory?> LinkMem { get; init; }
    public bool HasInclude => Links.Any(l => l.Kind == LinkVar.Include);
}

public sealed class CompiledRule
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public required AgentDef Agent { get; init; }
    public required RuleDef Def { get; init; }
    /// <summary>Порядок правила в агенте — третий ключ конфликтного множества (12.4).</summary>
    public required int Order { get; init; }
    /// <summary>Что видит правило: область агента и видимость системных элементов.</summary>
    public required AlphaView View { get; init; }
    public required Block Positive { get; init; }
    public required IReadOnlyList<Block> Negatives { get; init; }
    public bool Distinct => Def.Pattern.Distinct;

    /// <summary>Все памяти правила.</summary>
    public required IReadOnlySet<AlphaMemory> Memories { get; init; }
    /// <summary>Памяти положительного шаблона (вершины и рёбра).</summary>
    public required IReadOnlySet<AlphaMemory> PositiveMemories { get; init; }
    /// <summary>Памяти собственных элементов not-блоков: появление элемента в них может заблокировать совпадение.</summary>
    public required IReadOnlySet<AlphaMemory> NegativeMemories { get; init; }
    /// <summary>Атрибуты, которые читают условия join. Изменение других атрибутов без смены альфа-памяти
    /// совпадения правила не меняет.</summary>
    public required IReadOnlySet<string> JoinAttrs { get; init; }
    public required IReadOnlySet<string> PositiveVars { get; init; }

    /// <summary>TREAT: если альфа-память любого положительного условия пуста, соединение не выполняется.</summary>
    public bool IsActive => Positive.NodeMem.Values.All(m => m.Members.Count > 0)
                            && Positive.LinkMem.All(m => m is null || m.Members.Count > 0);

    /// <summary>Rule Compiler: разбирает шаблон на альфа-узлы (раздел 12.6). Одинаковые проверки получают общие узлы.</summary>
    public static CompiledRule Compile(string ruleId, string agentId, AgentDef agent, RuleDef def, int order, AlphaNetwork alpha, AlphaView? view = null)
    {
        view ??= AlphaView.Default;
        var p = def.Pattern;
        var posMem = p.Nodes.ToDictionary(n => n.Name, n => alpha.Register(AlphaSpec.For(n, view)));
        var pos = new Block
        {
            OwnNodes = p.Nodes, Links = p.Links, Joins = p.Joins, NodeMem = posMem,
            LinkMem = p.Links.Select(l => l.Kind == LinkVar.Edge ? alpha.Register(AlphaSpec.For(l, view)) : null).ToList(),
        };
        var negs = new List<Block>();
        var negMems = new HashSet<AlphaMemory>();
        foreach (var n in p.Nots)
        {
            var scope = new Dictionary<string, AlphaMemory>(posMem);
            foreach (var v in n.Nodes) negMems.Add(scope[v.Name] = alpha.Register(AlphaSpec.For(v, view)));
            var linkMem = n.Links.Select(l => l.Kind == LinkVar.Edge ? alpha.Register(AlphaSpec.For(l, view)) : null).ToList();
            negMems.UnionWith(linkMem.OfType<AlphaMemory>());
            negs.Add(new Block { OwnNodes = n.Nodes, Links = n.Links, Joins = n.Joins, NodeMem = scope, LinkMem = linkMem });
        }
        var posMems = posMem.Values.Concat(pos.LinkMem.OfType<AlphaMemory>()).ToHashSet();
        var all = new HashSet<AlphaMemory>(posMems);
        all.UnionWith(negMems);
        var joinAttrs = p.Joins.Concat(p.Nots.SelectMany(n => n.Joins)).SelectMany(j => new[] { j.LeftAttr, j.RightAttr }).ToHashSet();
        var rule = new CompiledRule
        {
            Id = ruleId, AgentId = agentId, Agent = agent, Def = def, Order = order, View = view, Positive = pos, Negatives = negs,
            Memories = all, PositiveMemories = posMems, NegativeMemories = negMems, JoinAttrs = joinAttrs,
            PositiveVars = p.Nodes.Select(n => n.Name).ToHashSet(),
        };
        foreach (var m in all) m.RuleIds.Add(ruleId);
        return rule;
    }
}

/// <summary>Совпадение шаблона. Key — устойчивый ключ «правило + набор id связанных элементов» для рефракции.</summary>
public sealed record Match(string RuleId, string Key, IReadOnlyDictionary<string, string> Vars, IReadOnlySet<string> Support)
{
    public static string MakeKey(IReadOnlyDictionary<string, string> vars) =>
        string.Join(";", vars.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
}
