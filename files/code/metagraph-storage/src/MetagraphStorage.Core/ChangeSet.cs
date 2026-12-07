using System.Text.Json;
using System.Text.Json.Serialization;

namespace MetagraphStorage;

public enum AuthorKind { User, Agent, Llm, System }

public sealed record Author(AuthorKind Kind, string Id)
{
    public static Author Agent(string id) => new(AuthorKind.Agent, id);
    public static Author User(string id) => new(AuthorKind.User, id);
    public static Author System(string id = "system") => new(AuthorKind.System, id);
    internal string KindName => Kind.ToString().ToLowerInvariant();
}

// ---- Операции (раздел 7.1). Ссылка на элемент — публичный UUID или псевдоним "$имя",
// выданный операцией создания этого же ChangeSet (аналог `as` в консеквенте правил).

[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(CreateElement), "create_element")]
[JsonDerivedType(typeof(CreateEdge), "create_edge")]
[JsonDerivedType(typeof(Include), "include")]
[JsonDerivedType(typeof(SetAttr), "set_attr")]
[JsonDerivedType(typeof(Disable), "disable")]
[JsonDerivedType(typeof(Restore), "restore")]
public abstract record Operation;

/// <summary>Создать вершину (она становится метавершиной, когда в неё что-то вложат).</summary>
public sealed record CreateElement : Operation
{
    public Dictionary<string, Value> Attrs { get; init; } = new();
    public Dictionary<string, Value> SystemAttrs { get; init; } = new();
    public string? Id { get; init; }
    public string? Alias { get; init; }
}

/// <summary>Ребро ⟨vS, vE, направленность, атрибуты⟩: узел nodetype=1 + связи 1 и 2.
/// Концы — вершины/метавершины.</summary>
public sealed record CreateEdge : Operation
{
    public required string Source { get; init; }
    public required string Target { get; init; }
    public Dictionary<string, Value> Attrs { get; init; } = new();
    public Dictionary<string, Value> SystemAttrs { get; init; } = new();
    public bool Directed { get; init; } = true;
    public string? Id { get; init; }
    public string? Alias { get; init; }
}

/// <summary>Вложить Child в Parent (связь 0). Цикл вложенности отклоняется.</summary>
public sealed record Include : Operation
{
    public required string Parent { get; init; }
    public required string Child { get; init; }
}

/// <summary>Записать значение атрибута. Если текущее значение то же, запись не создаётся.</summary>
public sealed record SetAttr : Operation
{
    public required string Element { get; init; }
    public required string Name { get; init; }
    public required Value Value { get; init; }
    public bool System { get; init; }
}

/// <summary>Отключить элемент. Физически не удаляется (принцип 4).</summary>
public sealed record Disable : Operation { public required string Element { get; init; } }

public sealed record Restore : Operation { public required string Element { get; init; } }

// ---- Предусловия

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Exists), "exists")]
[JsonDerivedType(typeof(AttrEquals), "attr_equals")]
public abstract record Precondition;

/// <summary>Элемент существует и не отключён.</summary>
public sealed record Exists(string Element) : Precondition;

/// <summary>Текущее значение атрибута равно Value (Value.Null — атрибута нет или он снят).</summary>
public sealed record AttrEquals(string Element, string Name, Value Value) : Precondition;

public sealed record ChangeSet
{
    public const int MaxOpsDefault = 500; // раздел 7.4

    public Guid ChangeSetId { get; init; } = Guid.NewGuid();
    public required Author Author { get; init; }
    public required List<Operation> Ops { get; init; }
    public List<Precondition> Preconditions { get; init; } = new();
    public string? SessionId { get; init; }
    /// <summary>ChangeSet-причина: цепочка «событие → активация → ChangeSet → событие».</summary>
    public Guid? CauseId { get; init; }
    public int CascadeDepth { get; init; }
    public string? Source { get; init; }
    public string? Reason { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static ChangeSet FromJson(string json) => JsonSerializer.Deserialize<ChangeSet>(json, Json)!;

    internal void Validate(int maxOps)
    {
        if (Ops.Count == 0) throw new InvalidChangeSetException("ChangeSet пуст");
        if (Ops.Count > maxOps)
            throw new InvalidChangeSetException($"в ChangeSet {Ops.Count} операций, максимум {maxOps} (раздел 7.4)");
    }
}

/// <param name="Created">псевдоним → публичный id созданного элемента</param>
public sealed record CommitResult(Guid ChangeSetId, long CommitSeq, DateTime CommitTime,
    bool Duplicate, IReadOnlyDictionary<string, string> Created);
