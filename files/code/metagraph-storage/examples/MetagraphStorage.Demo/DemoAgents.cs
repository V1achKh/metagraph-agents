using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MetagraphAgents.Demo;

/// <summary>
/// Демонстрационные агенты (раздел 12.10 архитектуры, список из «Укрупнённой архитектуры платформы v1»).
/// Агенты — данные: их описания лежат в examples/agents/*.json в формате раздела 12.3 и создаются тем же
/// AgentCatalog.CreateAgentAsync, что и любые другие (аналог POST /agents).
/// </summary>
public static class DemoAgents
{
    public const string Cards = "cards", Completeness = "completeness", Conflicts = "conflicts",
        Notifications = "notifications", Cascade = "cascade";

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "agents");

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Описание агента из файла. <paramref name="scope"/> — корни области агента (id метавершин):
    /// область зависит от данных, поэтому задаётся при создании, а не в файле.</summary>
    public static string Json(string name, IEnumerable<string>? scope = null)
    {
        var json = File.ReadAllText(Path.Combine(Folder, name + ".json"));
        if (scope is null) return json;
        var node = JsonNode.Parse(json)!.AsObject();
        node["scope"] = new JsonArray(scope.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        return node.ToJsonString(Readable);
    }

    /// <summary>
    /// Генератор правил для замера (раздел 12.10): правила распределены по типам и атрибутам, иначе одно изменение
    /// затронет все правила и выигрыша не будет. Правило i проверяет «элемент типа T{t}, у которого a{a} ≥ порог».
    /// По умолчанию 50 типов × 4 атрибута × 5 порогов = 1000 правил, по 5 правил на пару «тип, атрибут».
    /// </summary>
    public static string Generated(int types = 50, int attrs = 4, int thresholds = 5, int step = 10)
    {
        var rules = new List<string>();
        for (var i = 0; i < types * attrs * thresholds; i++)
        {
            var t = i % types;
            var a = i / types % attrs;
            var k = i / (types * attrs);
            rules.Add($$"""
              { "name": "G{{i}}: T{{t}}.a{{a}} ≥ {{k * step}}",
                "pattern": { "nodes": [ { "var": "?x", "type_name": "T{{t}}", "where": [["a{{a}}", ">=", {{k * step}}]] } ] },
                "ops": [ { "op": "set_attr", "element": "?x", "name": "g{{i}}", "value": true } ] }
            """);
        }
        var sb = new StringBuilder();
        sb.Append("""{ "name": "Сгенерированные правила", "rules": [""");
        sb.AppendJoin(",", rules);
        sb.Append("] }");
        return sb.ToString();
    }
}
