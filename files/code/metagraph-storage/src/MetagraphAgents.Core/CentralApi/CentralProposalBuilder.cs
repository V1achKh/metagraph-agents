using MetagraphStorage;

namespace MetagraphAgents.CentralApi;

internal static class CentralProposalBuilder
{
    public static IReadOnlyList<CentralProposalOperation> Translate(ChangeSet changeSet)
    {
        var creations = changeSet.Ops.OfType<CreateElement>()
            .Where(op => op.Alias is not null).ToDictionary(op => op.Alias!, StringComparer.Ordinal);
        var childrenByAlias = changeSet.Ops.OfType<Include>()
            .Where(op => creations.ContainsKey(op.Parent)).ToLookup(op => op.Parent, StringComparer.Ordinal);
        var operations = new List<CentralProposalOperation>(changeSet.Ops.Count);

        foreach (var operation in changeSet.Ops)
        {
            switch (operation)
            {
                case CreateElement element:
                    if (element.Id is not null || element.SystemAttrs.Count != 1
                        || element.SystemAttrs.GetValueOrDefault("type_name") is not { Type: "string", Text: { Length: > 0 } type })
                        throw new NotSupportedException("HTTP-создание требует type_name; пользовательский ID и другие системные атрибуты не поддерживаются.");
                    if (element.Attrs.ContainsKey("type_name"))
                        throw new NotSupportedException("Имя type_name зарезервировано для стереотипа API.");
                    // The API documents children for a new element. This folds those inclusions into
                    // its creation request without sending undocumented temporary GEP identifiers.
                    var children = element.Alias is { } alias
                        ? childrenByAlias[alias].Select(op => ExistingId(op.Child)).Distinct(StringComparer.Ordinal).ToArray()
                        : [];
                    var attrs = element.Attrs.ToDictionary(pair => pair.Key, pair => ToLiteral(pair.Value), StringComparer.Ordinal);
                    operations.Add(new CentralProposalOperation("CreateElement", new CentralCreateElement(type, attrs, children)));
                    break;
                case Include include when creations.ContainsKey(include.Parent):
                    break;
                case Include include:
                    operations.Add(MutateLink("Contains", include.Parent, include.Child));
                    break;
                case CreateEdge edge:
                    if (edge.Id is not null || !edge.Directed || edge.Attrs.Count != 0 || edge.SystemAttrs.Count != 0)
                        throw new NotSupportedException("API поддерживается для направленной связи Edge без атрибутов или заданного ID.");
                    operations.Add(MutateLink("Edge", edge.Source, edge.Target));
                    break;
                case SetAttr attr:
                    if (attr.System || attr.Name == "type_name")
                        throw new NotSupportedException("Системные атрибуты через API не изменяются.");
                    var payload = attr.Value.IsNull
                        ? new UpdateAttributes(null, [attr.Name])
                        : new UpdateAttributes(new Dictionary<string, CentralLiteral> { [attr.Name] = ToLiteral(attr.Value) }, null);
                    operations.Add(new CentralProposalOperation("UpdateElement", payload, ExistingId(attr.Element)));
                    break;
                default:
                    throw new NotSupportedException($"У операции {operation.GetType().Name} нет поддерживаемого отображения в центральном API.");
            }
        }
        return operations;
    }

    private static CentralProposalOperation MutateLink(string kind, string from, string to) =>
        new("MutateLink", new LinkMutation(kind, ExistingId(from), ExistingId(to), Active: true));

    private static string ExistingId(string id)
    {
        if (id.StartsWith('$'))
            throw new NotSupportedException($"API не описывает ссылку {id} на новый элемент внутри пакета. Для новой метавершины можно указать существующих детей через include.");
        if (id.StartsWith("central-edge:", StringComparison.Ordinal))
            throw new NotSupportedException("Синтетический идентификатор ребра из подграфа нельзя передать в API как GepId.");
        return id;
    }

    private static CentralLiteral ToLiteral(Value value)
    {
        if (value is { Type: "ref", Text: { } reference }) ExistingId(reference);
        return CentralGraphSnapshot.WriteLiteral(value);
    }

    private sealed record UpdateAttributes(IReadOnlyDictionary<string, CentralLiteral>? SetAttributes,
        IReadOnlyList<string>? RemoveAttributes);

    private sealed record LinkMutation(string Kind, string FromId, string ToId, bool Active);
}
