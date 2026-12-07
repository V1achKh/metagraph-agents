using System.Text;
using MetagraphAgents;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

/// <summary>
/// Главный тест среды (раздел 12.11): инкрементальный результат сети совпадает с полным прогоном шаблонов.
/// Случайная последовательность ChangeSet; после каждого — сравнение активаций сети с эталонным перебором на том же снимке.
/// </summary>
[Collection("pg")]
public sealed class NetworkEquivalenceTests(PostgresFixture pg)
{
    // Операции правил здесь не исполняются (проверяется только сопоставление), поэтому они однотипные.
    private const string Ops = """ "ops": [ { "op": "set_attr", "element": "?a", "name": "seen", "value": 1 } ] """;

    private static readonly string OpsX = Ops.Replace("?a", "?x");

    private static readonly string Rules = $$"""
    { "name": "Эквивалентность", "rules": [
      { "name": "R1 один узел", "pattern": { "nodes": [ { "var": "?a", "type_name": "A", "where": [["n", ">=", 2]] } ] }, {{Ops}} },
      { "name": "R2 ребро", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ] }, {{Ops}} },
      { "name": "R3 ребро с условием и join", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "var": "?e", "kind": "edge", "from": "?a", "to": "?b", "where": [["label", "=", "x"]] } ],
          "join": [ ["?a.n", "<", "?b.n"] ] }, {{Ops}} },
      { "name": "R4 вложенность", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "kind": "include", "from": "?a", "to": "?b" } ] }, {{Ops}} },
      { "name": "R5 not по ребру", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ],
          "not": [ { "nodes": [ { "var": "?b", "type_name": "B" } ], "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ] } ] }, {{Ops}} },
      { "name": "R6 путь A-B-A", "pattern": { "nodes": [ { "var": "?x", "type_name": "A" }, { "var": "?y", "type_name": "B" }, { "var": "?z", "type_name": "A" } ],
          "links": [ { "kind": "edge", "from": "?x", "to": "?y" }, { "kind": "edge", "from": "?y", "to": "?z" } ], "distinct": true }, {{OpsX}} },
      { "name": "R7 missing и exists", "pattern": { "nodes": [ { "var": "?a", "type_name": "A", "where": [["tag", "missing"], ["n", "exists"]] } ] }, {{Ops}} },
      { "name": "R8 not по вложенности", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ],
          "not": [ { "nodes": [ { "var": "?c", "type_name": "B", "where": [["n", ">", 1]] } ], "links": [ { "kind": "include", "from": "?a", "to": "?c" } ] } ] }, {{Ops}} },
      { "name": "R9 join равенство", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "A" } ],
          "links": [ { "var": "?e", "kind": "edge", "from": "?a", "to": "?b" } ], "join": [ ["?a.n", "=", "?b.n"] ] }, {{Ops}} },
      { "name": "R10 общие проверки с R1", "pattern": { "nodes": [ { "var": "?a", "type_name": "A", "where": [["n", ">=", 2], ["tag", "exists"]] } ] }, {{Ops}} },
      { "name": "R11 not с join внутри", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ],
          "not": [ { "nodes": [ { "var": "?b", "type_name": "B" } ], "links": [ { "kind": "edge", "from": "?b", "to": "?a" } ], "join": [ ["?a.n", "<=", "?b.n"] ] } ] }, {{Ops}} },
      { "name": "R12 not из цепочки двух элементов", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ],
          "not": [ { "nodes": [ { "var": "?b", "type_name": "B" }, { "var": "?c", "type_name": "A" } ],
                     "links": [ { "kind": "edge", "from": "?a", "to": "?b" }, { "kind": "edge", "from": "?b", "to": "?c" } ] } ] }, {{Ops}} },
      { "name": "R13 not без своих элементов (нет обратного ребра)", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ],
          "not": [ { "links": [ { "kind": "edge", "from": "?b", "to": "?a", "where": [["label", "=", "x"]] } ] } ] }, {{Ops}} },
      { "name": "R14 not из двух несвязанных частей", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ],
          "not": [ { "nodes": [ { "var": "?c", "type_name": "B", "where": [["tag", "exists"]] }, { "var": "?d", "type_name": "A" } ],
                     "links": [ { "kind": "edge", "from": "?a", "to": "?c" }, { "kind": "include", "from": "?d", "to": "?b" } ] } ] }, {{Ops}} },
      { "name": "R15 not: не вложен ни в один B", "pattern": { "nodes": [ { "var": "?a", "type_name": "A", "where": [["n", ">", 0]] } ],
          "not": [ { "nodes": [ { "var": "?p", "type_name": "B" } ], "links": [ { "kind": "include", "from": "?p", "to": "?a" } ] } ] }, {{Ops}} },
      { "name": "R16 два not и join с внешней переменной", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "A" } ],
          "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ], "distinct": true,
          "not": [ { "nodes": [ { "var": "?c", "type_name": "B" } ], "links": [ { "kind": "edge", "from": "?c", "to": "?b" } ], "join": [ ["?c.n", ">", "?a.n"] ] },
                   { "nodes": [ { "var": "?d", "type_name": "B" } ], "links": [ { "kind": "include", "from": "?a", "to": "?d" } ] } ] }, {{Ops}} },
      { "name": "R17 вершина любого типа и ребро любого типа", "pattern": { "nodes": [ { "var": "?a", "where": [["tag", "exists"]] }, { "var": "?b" } ],
          "links": [ { "var": "?e", "kind": "edge", "from": "?a", "to": "?b" } ] }, {{Ops}} },
      { "name": "R18 любая вершина без tag (системные элементы не видны)", "pattern": { "nodes": [ { "var": "?a", "where": [["tag", "missing"]] } ] }, {{Ops}} }
    ] }
    """;

    // Агент с областью: видит только то, что вложено в корень (напрямую или через вложенные контейнеры).
    private static string ScopedRules(string root) => $$"""
    { "name": "В области", "scope": ["{{root}}"], "rules": [
      { "name": "S1 узел", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ] }, {{Ops}} },
      { "name": "S2 ребро", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "var": "?e", "kind": "edge", "from": "?a", "to": "?b" } ] }, {{Ops}} },
      { "name": "S3 not по ребру", "pattern": { "nodes": [ { "var": "?a", "type_name": "A" } ],
          "not": [ { "nodes": [ { "var": "?b", "type_name": "B" } ], "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ] } ] }, {{Ops}} },
      { "name": "S4 вложенность", "pattern": { "nodes": [ { "var": "?a" }, { "var": "?b", "type_name": "B" } ],
          "links": [ { "kind": "include", "from": "?a", "to": "?b" } ] }, {{Ops}} }
    ] }
    """;

    // Агент, которому видны системные элементы.
    private static readonly string SystemRules = $$"""
    { "name": "Системный", "system": true, "rules": [
      { "name": "Y1 правила", "pattern": { "nodes": [ { "var": "?a", "where": [["kind", "=", "rule"]] } ] }, {{Ops}} },
      { "name": "Y2 всё с n", "pattern": { "nodes": [ { "var": "?a", "where": [["n", ">=", 3]] } ] }, {{Ops}} }
    ] }
    """;

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    public async Task Network_matches_equal_full_recomputation_after_every_changeset(int seed)
    {
        await using var e = await AgentEnv.StartAsync(pg);
        var root = await e.Create("Root", new());
        await AgentCatalog.CreateAgentAsync(e.Writer, Rules);
        await AgentCatalog.CreateAgentAsync(e.Writer, ScopedRules(root));
        await AgentCatalog.CreateAgentAsync(e.Writer, SystemRules);
        await e.Engine.InitializeAsync();
        Assert.Equal(24, e.Engine.Network.Rules.Count);
        Assert.Empty(e.Engine.Problems);

        var rnd = new Random(seed);
        var vertices = new List<string> { root };      // все созданные вершины; корень области тоже участвует в операциях
        var edges = new List<string>();
        var log = new StringBuilder();
        var rejected = 0;

        // 100 принятых ChangeSet; случайные операции часто отклоняются хранилищем (цикл вложенности, повторное отключение) — это нормально
        var accepted = 0;
        for (var step = 0; accepted < 100 && step < 400; step++)
        {
            var op = Next(rnd, vertices, edges, log);
            try { await e.Writer.SubmitAsync(new ChangeSet { Author = AgentEnv.Me, Ops = op.Ops }); op.OnOk?.Invoke(); accepted++; }
            catch (ChangeSetRejectedException) { rejected++; continue; }
            await e.Engine.ProcessEventsAsync();
            e.Engine.TakeReady();                                         // правила не исполняем, проверяем только сопоставление
            await AssertSameAsync(e, $"seed={seed} step={step} после {op.Name}\n{log}");
        }
        Assert.True(accepted == 100, $"слишком много отказов: принято {accepted}, отклонено {rejected}");
        Assert.True(e.Engine.Network.AllActive().Count() > 5, "случайный прогон не породил совпадений — тест бессодержателен");
    }

    private static async Task AssertSameAsync(AgentEnv e, string context)
    {
        var expected = await e.Engine.ReferenceMatchesAsync();
        foreach (var (ruleId, rule) in e.Engine.Network.Rules)
        {
            var actual = e.Engine.Network.ActiveMatches(ruleId).Keys.ToHashSet();
            if (!actual.SetEquals(expected[ruleId]))
                Assert.Fail($"правило '{rule.Def.Name}': сеть и полный прогон разошлись\n  только в сети: {string.Join(" | ", actual.Except(expected[ruleId]))}\n  только в эталоне: {string.Join(" | ", expected[ruleId].Except(actual))}\n{context}");
        }
    }

    private sealed record Step(string Name, List<Operation> Ops, Action? OnOk = null);

    private static Step Next(Random rnd, List<string> vertices, List<string> edges, StringBuilder log)
    {
        string Pick(List<string> l) => l[rnd.Next(l.Count)];
        var r = rnd.Next(100);
        if (vertices.Count < 4 || r < 20)
        {
            var type = rnd.Next(2) == 0 ? "A" : "B";
            var id = Guid.NewGuid().ToString();
            var attrs = new Dictionary<string, Value> { ["n"] = rnd.Next(0, 4) };
            if (rnd.Next(3) == 0) attrs["tag"] = "t";
            log.AppendLine($"create {type} {id[..4]} n={attrs["n"]}");
            return new Step("create", [new CreateElement { Id = id, Attrs = attrs, SystemAttrs = { ["type_name"] = type } }], () => vertices.Add(id));
        }
        if (r < 50)
        {
            var (a, b) = (Pick(vertices), Pick(vertices));
            var id = Guid.NewGuid().ToString();
            var attrs = new Dictionary<string, Value>();
            if (rnd.Next(2) == 0) attrs["label"] = rnd.Next(2) == 0 ? "x" : "y";
            log.AppendLine($"edge {a[..4]}->{b[..4]} {id[..4]}");
            return new Step("edge", [new CreateEdge { Id = id, Source = a, Target = b, Attrs = attrs }], () => edges.Add(id));
        }
        if (r < 62)
        {
            // вложение: половина — прямо в корень области агента (vertices[0]), остальное — куда попало
            var (p, c) = (rnd.Next(2) == 0 ? vertices[0] : Pick(vertices), Pick(vertices));
            log.AppendLine($"include {p[..4]}>{c[..4]}");
            return new Step("include", [new Include { Parent = p, Child = c }]);
        }
        if (r < 75)
        {
            var v = Pick(vertices);
            var n = rnd.Next(0, 4);
            log.AppendLine($"set n {v[..4]}={n}");
            return new Step("set n", [new SetAttr { Element = v, Name = "n", Value = n }]);
        }
        if (r < 80)
        {
            var v = Pick(vertices);
            var set = rnd.Next(2) == 0;
            log.AppendLine($"tag {v[..4]} {(set ? "set" : "clear")}");
            return new Step("tag", [new SetAttr { Element = v, Name = "tag", Value = set ? "t" : Value.Null }]);
        }
        if (r < 90)
        {
            var all = vertices.Concat(edges).ToList();
            var v = Pick(all);
            log.AppendLine($"disable {v[..4]}");
            return new Step("disable", [new Disable { Element = v }]);
        }
        var w = Pick(vertices.Concat(edges).ToList());
        log.AppendLine($"restore {w[..4]}");
        return new Step("restore", [new Restore { Element = w }]);
    }
}
