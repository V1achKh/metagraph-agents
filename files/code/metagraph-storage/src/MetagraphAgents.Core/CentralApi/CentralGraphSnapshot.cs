using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MetagraphStorage;

namespace MetagraphAgents.CentralApi;

/// <summary>Read-only projection of an API subgraph at one revision into the rule engine's graph model.</summary>
internal sealed class CentralGraphSnapshot : IGraphSnapshot
{
    private readonly Dictionary<string, ElementInfo> _elements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EdgeInfo> _edges = new(StringComparer.Ordinal);
    private readonly HashSet<(string Parent, string Child)> _inclusions = [];
    private readonly ILookup<string, EdgeInfo> _incident;
    private readonly ILookup<string, string> _children;
    private readonly ILookup<string, string> _parents;

    private const string OpaqueTypePrefix = "central:";

    public CentralGraphSnapshot(CentralSubgraph subgraph)
    {
        var nodes = subgraph.Elements
            .GroupBy(element => element.Id, StringComparer.Ordinal)
            .Select(group => group.MaxBy(element => element.Revision)!)
            .ToArray();

        foreach (var node in nodes)
        {
            var attrs = new Dictionary<string, Value>(StringComparer.Ordinal)
            {
                ["type_name"] = Value.Str(node.Type)
            };
            foreach (var (name, literal) in node.Attributes)
                if (name != "type_name" && ReadLiteral(literal) is { } value)
                    attrs.Add(name, value);
            _elements.Add(node.Id, new ElementInfo(node.Id, "vertex", true, attrs,
                new HashSet<string>(StringComparer.Ordinal) { "type_name" }));
        }

        foreach (var node in nodes)
            foreach (var child in node.Children ?? [])
                if (_elements.ContainsKey(child))
                    _inclusions.Add((node.Id, child));

        var links = subgraph.Links.Concat(subgraph.Elements.SelectMany(node => node.Links ?? []))
            .Where(link => _elements.ContainsKey(link.FromId) && _elements.ContainsKey(link.ToId))
            .ToArray();

        // An explicit Contains state is authoritative when the same pair is inferred from children.
        foreach (var group in links.Where(link => link.Kind == "Contains")
                     .GroupBy(link => (Parent: link.FromId, Child: link.ToId)))
        {
            if (Latest(group).Active)
                _inclusions.Add(group.Key);
            else
                _inclusions.Remove(group.Key);
        }

        // The API does not expose an edge ID or attributes. This projection supports one edge per
        // ordered tuple of endpoints and ports. Distinct tuples keep the same ID across revisions.
        foreach (var group in links.Where(link => link.Kind == "Edge")
                     .GroupBy(link => (link.FromId, link.ToId, link.SourcePort, link.TargetPort)))
        {
            var link = Latest(group);
            var (from, to, sourcePort, targetPort) = group.Key;
            var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { from, to, sourcePort, targetPort });
            var id = "central-edge:" + Convert.ToHexString(SHA256.HashData(identity));
            _edges.Add(id, new EdgeInfo(id, from, to));
            _elements.Add(id, new ElementInfo(id, "edge", link.Active,
                new Dictionary<string, Value>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)));
        }

        _incident = _edges.Values.Where(IsActive)
            .SelectMany(edge => edge.SourceId == edge.TargetId
                ? new[] { (Id: edge.SourceId, Edge: edge) }
                : new[] { (Id: edge.SourceId, Edge: edge), (Id: edge.TargetId, Edge: edge) })
            .ToLookup(item => item.Id, item => item.Edge, StringComparer.Ordinal);
        _children = _inclusions.ToLookup(link => link.Parent, link => link.Child, StringComparer.Ordinal);
        _parents = _inclusions.ToLookup(link => link.Child, link => link.Parent, StringComparer.Ordinal);
    }

    private static CentralLink Latest(IEnumerable<CentralLink> links) =>
        links.MaxBy(link => (link.Revision, !link.Active))!;

    private bool IsActive(EdgeInfo edge) => _elements[edge.EdgeId].Active;

    private static Value? ReadLiteral(CentralLiteral literal)
    {
        var json = literal.Value;
        if (json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return literal.DataType switch
        {
            "string" when json.ValueKind == JsonValueKind.String => Value.Str(json.GetString()!),
            "bool" when json.ValueKind is JsonValueKind.True or JsonValueKind.False => Value.Bool(json.GetBoolean()),
            "int64" when json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var number) => Value.Int(number),
            "float64" when json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var number)
                           && double.IsFinite(number) => Value.Float(number),
            "dateTime" when json.ValueKind == JsonValueKind.String && TryReadDateTime(json.GetString()!, out var dateTime)
                => Value.DateTime(dateTime),
            "gepRef" when json.ValueKind == JsonValueKind.String => Value.Ref(json.GetString()!),
            "gepRef" when json.ValueKind == JsonValueKind.Number && json.TryGetUInt64(out var id)
                => Value.Ref(id.ToString(CultureInfo.InvariantCulture)),
            // CondEval supports presence checks for opaque values and treats them as incomparable.
            _ => new Value(OpaqueTypePrefix + literal.DataType, json.GetRawText())
        };
    }

    private static bool TryReadDateTime(string text, out DateTimeOffset dateTime)
    {
        dateTime = default;
        // DateTimeOffset stores seven fractional digits. Keep more precise timestamps as opaque JSON.
        var fractional = text.IndexOf('.');
        if (fractional >= 0 && text.Length - fractional > 8 && char.IsAsciiDigit(text[fractional + 8]))
            return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dateTime);
    }

    internal static CentralLiteral WriteLiteral(Value value)
    {
        if (value.Type.StartsWith(OpaqueTypePrefix, StringComparison.Ordinal))
        {
            using var json = JsonDocument.Parse(value.Text ?? "null");
            return new CentralLiteral(value.Type[OpaqueTypePrefix.Length..], json.RootElement.Clone());
        }

        var dataType = value.Type switch
        {
            "int" => "int64",
            "float" => "float64",
            "datetime" => "dateTime",
            "ref" => "gepRef",
            "string" or "bool" => value.Type,
            _ => throw new InvalidChangeSetException($"тип атрибута '{value.Type}' не поддерживается API")
        };
        return new CentralLiteral(dataType, JsonSerializer.SerializeToElement(value.ToObject()));
    }

    public Task<ElementInfo?> GetElementAsync(string id) => Task.FromResult(_elements.GetValueOrDefault(id));

    public Task<IReadOnlyList<ElementInfo>> GetElementsAsync(IReadOnlyCollection<string> ids) =>
        Task.FromResult<IReadOnlyList<ElementInfo>>(ids.Select(id => _elements.GetValueOrDefault(id)).OfType<ElementInfo>().ToArray());

    public Task<IReadOnlyList<ElementInfo>> ListElementsAsync() =>
        Task.FromResult<IReadOnlyList<ElementInfo>>(_elements.Values.ToArray());

    public Task<IReadOnlyList<EdgeInfo>> GetEdgesOfAsync(string nodeId) =>
        Task.FromResult<IReadOnlyList<EdgeInfo>>(_incident[nodeId].ToArray());

    public Task<EdgeInfo?> GetEdgeAsync(string edgeId) => Task.FromResult(_edges.GetValueOrDefault(edgeId));

    public Task<IReadOnlyList<EdgeInfo>> ListEdgesAsync(bool includeDisabled = false) =>
        Task.FromResult<IReadOnlyList<EdgeInfo>>(_edges.Values.Where(edge => includeDisabled || IsActive(edge)).ToArray());

    public Task<IReadOnlyList<(string Parent, string Child)>> ListInclusionsAsync(bool includeDisabled = false) =>
        Task.FromResult<IReadOnlyList<(string, string)>>(_inclusions.ToArray());

    public Task<IReadOnlyList<string>> GetChildrenAsync(string id) =>
        Task.FromResult<IReadOnlyList<string>>(_children[id].ToArray());

    public Task<IReadOnlyList<string>> GetParentsAsync(string id) =>
        Task.FromResult<IReadOnlyList<string>>(_parents[id].ToArray());

    public Task<IReadOnlyList<ElementInfo>> FindByAttrAsync(string name, Value value) =>
        Task.FromResult<IReadOnlyList<ElementInfo>>(_elements.Values.Where(element => element.Active && element.Get(name) == value).ToArray());
}
