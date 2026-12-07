using MetagraphStorage;

namespace MetagraphAgents.Rules;

/// <summary>Ошибка в описании агента или правила.</summary>
public sealed class RuleException(string message) : Exception(message);

/// <summary>Условие на атрибут: =, !=, &lt;, &lt;=, &gt;, &gt;=, exists, missing (раздел 12.3).</summary>
public sealed record Cond(string Attr, string Op, Value? Value);

/// <summary>Переменная-вершина шаблона. Тип — по системному атрибуту type_name (пока нет модуля типов, раздел 10).</summary>
public sealed record NodeVar(string Name, string? TypeName, IReadOnlyList<Cond> Where);

/// <summary>Связь между переменными: ребро (с условиями на атрибуты ребра, опциональной переменной) или вложенность.</summary>
public sealed record LinkVar(string? Name, string Kind, string From, string To, IReadOnlyList<Cond> Where, string? EdgeTypeName = null)
{
    public const string Edge = "edge", Include = "include";
}

/// <summary>Условие, связывающее две переменные: ?a.attr op ?b.attr.</summary>
public sealed record JoinCond(string LeftVar, string LeftAttr, string Op, string RightVar, string RightAttr);

/// <summary>Отрицание: «такого подфрагмента нет». Ссылается на переменные основного шаблона.</summary>
public sealed record NegBlock(IReadOnlyList<NodeVar> Nodes, IReadOnlyList<LinkVar> Links, IReadOnlyList<JoinCond> Joins);

/// <param name="Distinct">true — разные переменные-вершины обязаны указывать на разные элементы (инъективное сопоставление)</param>
public sealed record Pattern(IReadOnlyList<NodeVar> Nodes, IReadOnlyList<LinkVar> Links,
    IReadOnlyList<JoinCond> Joins, IReadOnlyList<NegBlock> Nots, bool Distinct = false);

/// <summary>Значение в консеквенте: литерал, ссылка на элемент (?v) или атрибут связанного элемента (?v.attr).</summary>
public sealed record Expr(Value? Literal, string? Var, string? Attr)
{
    public static Expr Lit(Value v) => new(v, null, null);
    public bool IsLiteral => Literal is not null;
}

public static class OpNames
{
    public const string CreateElement = "create_element", CreateEdge = "create_edge", Include = "include",
        SetAttr = "set_attr", DisableElement = "disable_element", RestoreElement = "restore_element";
    public static readonly string[] All = [CreateElement, CreateEdge, Include, SetAttr, DisableElement, RestoreElement];
}

/// <summary>Операция консеквента (раздел 12.3): ChangeSet-операция с подстановкой переменных.</summary>
public sealed record RuleOp(string Op, string? As = null, string? TypeName = null,
    IReadOnlyDictionary<string, Expr>? Attrs = null, string? From = null, string? To = null,
    string? Element = null, string? Name = null, Expr? Value = null, string? Parent = null, string? Child = null);

public sealed record RuleDef(string Name, int Salience, Pattern Pattern, IReadOnlyList<RuleOp> Ops, string SourceJson);

/// <param name="Scope">Область агента: id корневых метавершин (ребро e4 лекции). Пусто — весь пользовательский граф.</param>
/// <param name="System">true — правила агента видят системные элементы (агенты, правила, узлы альфа-сети).
/// Менять их напрямую агент всё равно не может: только через proposal.</param>
public sealed record AgentDef(string Name, string Mode, bool Enabled, IReadOnlyList<RuleDef> Rules, string SourceJson,
    IReadOnlyList<string>? Scope = null, bool System = false)
{
    public const string Direct = "direct", Proposal = "proposal";
    public IReadOnlyList<string> ScopeRoots => Scope ?? [];
}
