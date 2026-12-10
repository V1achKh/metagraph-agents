using System.Text.Json;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

public sealed class BetaNetworkTests
{
    [Fact]
    public async Task Parallel_edges_preserve_anonymous_activations_until_the_last_support_disappears()
    {
        var networks = new Networks(Pair("anonymous"), Pair("named", "?e"));
        await networks.ApplyAsync([.. Vertex("a", "A", 0), .. Vertex("b", "B", 0), .. Edge("e1", "a", "b")]);

        var delta = await networks.ApplyAsync([Attribute("a", "n", 1), Attribute("b", "n", 1)]);
        AssertKeys(["anonymous:?a=a;?b=b", "named:?a=a;?b=b;?e=e1"], Keys(delta.Activated), "оба конца вошли в альфа-память");

        delta = await networks.ApplyAsync(Edge("e2", "a", "b"));
        AssertKeys(["named:?a=a;?b=b;?e=e2"], Keys(delta.Activated), "параллельное ребро");
        delta = await networks.ApplyAsync([Status("e1", active: false)]);
        AssertKeys(["named:?a=a;?b=b;?e=e1"], Keys(delta.Retracted), "снятие первой опоры");

        delta = await networks.ApplyAsync([Status("e2", active: false), .. Edge("e3", "a", "b")]);
        AssertKeys(["named:?a=a;?b=b;?e=e2"], Keys(delta.Retracted), "замена ребра в одном пакете");
        AssertKeys(["named:?a=a;?b=b;?e=e3"], Keys(delta.Activated), "замена ребра в одном пакете");

        delta = await networks.ApplyAsync([Status("a", active: false), Status("a", active: true), Attribute("e3", "label", "y"), Attribute("e3", "label", "x")]);
        Assert.Empty(delta.Activated);
        Assert.Empty(delta.Retracted);
        await networks.ApplyAsync([Attribute("b", "n", 0)]);
        await networks.ApplyAsync([Attribute("b", "n", 2)]);
        await networks.ApplyAsync([Attribute("a", "n", 0)]);
        await networks.ApplyAsync([Attribute("a", "n", 2)]);
        delta = await networks.ApplyAsync([Attribute("e3", "label", Value.Null)]);
        AssertKeys(["anonymous:?a=a;?b=b", "named:?a=a;?b=b;?e=e3"], Keys(delta.Retracted), "снятие последней опоры");
        Assert.Empty(networks.Beta.AllActive());
    }

    [Fact]
    public async Task A_fact_can_fill_multiple_occurrences_and_distinct_is_checked_for_vertices()
    {
        var flexible = Path("flexible", distinct: false);
        var distinct = Path("distinct", distinct: true);
        var loop = Rule("loop", [Node("?a", "A")], [Link("?a", "?a", "?e")]);
        var networks = new Networks(flexible, distinct, loop);

        var delta = await networks.ApplyAsync([.. Vertex("a", "A", 1), .. Edge("loop", "a", "a")]);
        AssertKeys(
            ["flexible:?a=a;?b=a;?c=a;?e=loop;?f=loop", "loop:?a=a;?e=loop"],
            Keys(delta.Activated), "одна вершина и одно ребро в нескольких позициях");
        Assert.Empty(networks.Beta.ActiveMatches("distinct"));

        await networks.ApplyAsync([.. Vertex("b", "A", 1), .. Vertex("c", "A", 1), .. Edge("ab", "a", "b"), .. Edge("bc", "b", "c")]);
        AssertKeys(["?a=a;?b=b;?c=c;?e=ab;?f=bc"], networks.Beta.ActiveMatches("distinct").Keys, "простой путь");
        await networks.ApplyAsync([Status("loop", active: false), Status("b", active: false)]);
        Assert.Empty(networks.Beta.AllActive());
        await networks.ApplyAsync([Status("b", active: true), Status("loop", active: true)]);
        Assert.Equal(3, networks.Beta.ActiveMatches("flexible").Count);
    }

    [Fact]
    public async Task Rules_share_prefixes_and_late_registration_fills_existing_facts()
    {
        var prefix = Rule("prefix", [Node("?a", "A"), Node("?b", "B")], [Link("?a", "?b", "?e")]);
        var continuation = Rule("continuation", [Node("?x", "A"), Node("?y", "B"), Node("?z", "C")],
            [Link("?x", "?y", "?e"), Link("?y", "?z", "?f")]);
        var prefixOnly = new Networks(prefix);
        var continuationOnly = new Networks(continuation);
        var shared = new Networks(prefix);
        await shared.ApplyAsync([.. Vertex("a", "A", 1), .. Vertex("b", "B", 1), .. Vertex("c", "C", 1),
            .. Edge("ab", "a", "b"), .. Edge("bc", "b", "c")]);

        var delta = await shared.RegisterAsync(continuation);
        AssertKeys(["continuation:?e=ab;?f=bc;?x=a;?y=b;?z=c"], Keys(delta.Activated), "добавление продукции");
        Assert.True(shared.Beta.BetaNodeCount < prefixOnly.Beta.BetaNodeCount + continuationOnly.Beta.BetaNodeCount);
        Assert.True(shared.Beta.BetaPartialTokenCount > 0);

        delta = await shared.ApplyAsync([Status("bc", active: false)]);
        AssertKeys(["continuation:?e=ab;?f=bc;?x=a;?y=b;?z=c"], Keys(delta.Retracted), "снятие совпадения только у длинного правила");
        Assert.Single(shared.Beta.ActiveMatches("prefix"));
        await shared.ApplyAsync([Status("bc", active: true)]);
        await shared.ApplyAsync([Status("ab", active: false)]);
        Assert.Empty(shared.Beta.AllActive());
        Assert.True(shared.Beta.BetaTokenCount < shared.Beta.PeakBetaTokenCount);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(19)]
    [InlineData(43)]
    public async Task Seeded_batches_match_full_reference_and_treat_after_every_batch(int seed)
    {
        RuleDef[] rules = [Pair("anonymous"), Pair("named", "?e"), Path("paths", distinct: false), Path("distinct", distinct: true),
            Rule("eligible", [Node("?a", null)], []),
            Rule("incoming", [Node("?b", "B"), Node("?a", "A")], [Link("?a", "?b", "?e")]),
            Rule("two_edges", [Node("?a", "A"), Node("?b", "B")], [Link("?a", "?b", "?e"), Link("?a", "?b", "?f")])];
        var networks = new Networks(rules);
        var random = new Random(seed);
        var vertices = Enumerable.Range(0, 7).Select(i => $"v{i}").ToArray();
        var edges = Enumerable.Range(0, 12).Select(i => $"e{i}").ToArray();
        var facts = vertices.Concat(edges).ToArray();
        await networks.ApplyAsync([
            .. vertices.SelectMany((id, i) => Vertex(id, i < 4 ? "A" : "B", 1)),
            .. Edge(edges[0], vertices[0], vertices[1]), .. Edge(edges[1], vertices[1], vertices[2]),
            .. Edge(edges[2], vertices[0], vertices[4]), .. Edge(edges[3], vertices[0], vertices[4]),
            .. edges.Skip(4).SelectMany(id => Edge(id, vertices[random.Next(vertices.Length)], vertices[random.Next(vertices.Length)]))]);

        var active = facts.ToDictionary(id => id, _ => true);
        var activated = new HashSet<string>();
        var retracted = new HashSet<string>();
        for (var batch = 0; batch < 120; batch++)
        {
            var events = new List<OutboxEvent>();
            var size = random.Next(1, 5);
            for (var i = 0; i < size; i++)
            {
                var vertex = vertices[random.Next(vertices.Length)];
                var edge = edges[random.Next(edges.Length)];
                switch (random.Next(6))
                {
                    case 0:
                        events.Add(Attribute(vertex, "n", random.Next(3)));
                        break;
                    case 1:
                        events.Add(Attribute(edge, "label", random.Next(3) switch { 0 => "x", 1 => "y", _ => Value.Null }));
                        break;
                    case 2:
                        events.Add(Attribute(vertex, "type_name", random.Next(2) == 0 ? "A" : "B", system: true));
                        break;
                    case 3:
                        events.Add(Attribute(edge, "type_name", random.Next(2) == 0 ? "Flow" : "Other", system: true));
                        break;
                    case 4:
                        active[vertex] = !active[vertex];
                        events.Add(Status(vertex, active[vertex]));
                        break;
                    case 5:
                        active[edge] = !active[edge];
                        events.Add(Status(edge, active[edge]));
                        break;
                }
            }

            var delta = await networks.ApplyAsync(events, $"seed={seed}, batch={batch}");
            activated.UnionWith(delta.Activated.Select(match => match.RuleId));
            retracted.UnionWith(delta.Retracted.Select(match => match.RuleId));
        }

        Assert.NotEmpty(activated);
        AssertKeys(rules.Select(rule => rule.Name), retracted, $"seed={seed}, правила со снятыми активациями");
    }

    [Fact]
    public async Task Unsupported_patterns_are_rejected_before_changing_the_network()
    {
        var valid = Pair("valid");
        var p = valid.Pattern;
        var networks = new Networks(valid);
        var nodeCount = networks.Beta.BetaNodeCount;
        var alphaCount = networks.Beta.Alpha.NodeCount;
        RuleDef[] unsupported =
        [
            valid with { Name = "negative", Pattern = p with { Nots = [new NegBlock([Node("?c", "A")], [], [])] } },
            valid with { Name = "include", Pattern = p with { Links = [new LinkVar(null, LinkVar.Include, "?a", "?b", [])] } },
            valid with { Name = "join", Pattern = p with { Joins = [new JoinCond("?a", "n", "<", "?b", "n")] } },
            valid with { Name = "disconnected", Pattern = p with { Links = [] } }
        ];
        var agent = new AgentDef("test", AgentDef.Direct, true, [valid, .. unsupported], "");
        foreach (var rule in unsupported)
            Assert.Throws<NotSupportedException>(() => networks.Beta.Compile(rule.Name, "test", agent, rule, 1));
        Assert.Throws<NotSupportedException>(() => networks.Beta.Compile("scope", "test", agent, valid, 1, ["a"]));
        Assert.Throws<NotSupportedException>(() => networks.Beta.Compile("agent-scope", "test", agent with { Scope = ["a"] }, valid, 1));
        Assert.Equal(nodeCount, networks.Beta.BetaNodeCount);
        Assert.Equal(alphaCount, networks.Beta.Alpha.NodeCount);
        AssertKeys(["valid"], networks.Beta.Rules.Keys, "правила после отклонения неподдерживаемых шаблонов");

        await networks.ApplyAsync([.. Vertex("a", "A", 1), .. Vertex("b", "B", 1), .. Edge("ab", "a", "b")]);
        Assert.Single(networks.Beta.AllActive());
    }

    private static RuleDef Pair(string name, string? edgeVar = null) =>
        Rule(name, [Node("?a", "A"), Node("?b", "B")], [Link("?a", "?b", edgeVar)]);

    private static RuleDef Path(string name, bool distinct) =>
        Rule(name, [Node("?a", "A"), Node("?b", "A"), Node("?c", "A")],
            [Link("?a", "?b", "?e"), Link("?b", "?c", "?f")], distinct);

    private static RuleDef Rule(string name, IReadOnlyList<NodeVar> nodes, IReadOnlyList<LinkVar> links, bool distinct = false) =>
        new(name, 0, new Pattern(nodes, links, [], [], distinct), [], "");

    private static NodeVar Node(string name, string? type) => new(name, type, [new Cond("n", ">=", 1)]);

    private static LinkVar Link(string from, string to, string? name) =>
        new(name, LinkVar.Edge, from, to, [new Cond("label", "=", "x")], "Flow");

    private static OutboxEvent[] Vertex(string id, string type, int n) =>
        [Event("ElementAdded", new { id, kind = "vertex" }), Attribute(id, "type_name", type, system: true), Attribute(id, "n", n)];

    private static OutboxEvent[] Edge(string id, string from, string to) =>
    [
        Event("ElementAdded", new { id, kind = "edge" }),
        Event("LinkAdded", new { id1 = id, id2 = from, linktype = LinkTypes.EdgeSource }),
        Event("LinkAdded", new { id1 = id, id2 = to, linktype = LinkTypes.EdgeTarget }),
        Attribute(id, "type_name", "Flow", system: true),
        Attribute(id, "label", "x")
    ];

    private static OutboxEvent Attribute(string id, string name, Value value, bool system = false) =>
        Event("AttributeChanged", new { element = id, name, system, @new = value });

    private static OutboxEvent Status(string id, bool active) =>
        Event(active ? "ElementRestored" : "ElementDisabled", new { id });

    private static OutboxEvent Event(string kind, object payload) =>
        new(0, 0, DateTime.UnixEpoch, kind, "user", "test", null, 0, JsonSerializer.SerializeToElement(payload));

    private static IEnumerable<string> Keys(IEnumerable<Match> matches) =>
        matches.Select(match => $"{match.RuleId}:{match.Key}");

    private static void AssertKeys(IEnumerable<string> expected, IEnumerable<string> actual, string context)
    {
        var expectedList = expected.Order(StringComparer.Ordinal).ToArray();
        var actualList = actual.Order(StringComparer.Ordinal).ToArray();
        Assert.True(expectedList.SequenceEqual(actualList),
            $"{context}\nОжидалось: {string.Join(" | ", expectedList)}\nПолучено: {string.Join(" | ", actualList)}");
    }

    private sealed class Networks
    {
        private readonly WorkingMemory _memory = new();
        private readonly RuleNetwork _treat;
        private readonly List<ReferenceRule> _rules = new();
        private HashSet<string> _before = new();
        private long _commit;
        public BetaRuleNetwork Beta { get; }

        public Networks(params RuleDef[] rules)
        {
            Beta = new BetaRuleNetwork(_memory);
            _treat = new RuleNetwork(_memory);
            Fill(rules);
        }

        public async Task<NetworkDelta> RegisterAsync(params RuleDef[] rules)
        {
            var (beta, treat) = Fill(rules);
            return await CheckAsync(beta, treat, "регистрация новых правил");
        }

        private (NetworkDelta Beta, NetworkDelta Treat) Fill(RuleDef[] rules)
        {
            var agent = new AgentDef("test", AgentDef.Direct, true, rules, "");
            var beta = new List<CompiledRule>();
            var treat = new List<CompiledRule>();
            foreach (var rule in rules)
            {
                beta.Add(Beta.Compile(rule.Name, "test", agent, rule, _rules.Count));
                treat.Add(_treat.Compile(rule.Name, "test", agent, rule, _rules.Count));
                _rules.Add(new ReferenceRule(rule.Name, rule, [], false));
            }

            return (Beta.FillNew(beta), _treat.FillNew(treat));
        }

        public async Task<NetworkDelta> ApplyAsync(IEnumerable<OutboxEvent> events, string? context = null)
        {
            var change = _memory.Apply(++_commit, events);
            return await CheckAsync(Beta.Apply(change), _treat.Apply(change), context ?? $"пакет {_commit}");
        }

        private async Task<NetworkDelta> CheckAsync(NetworkDelta beta, NetworkDelta treat, string context)
        {
            var reference = await FullMatcher.ComputeAsync(_memory, _rules);
            var expected = new HashSet<string>();
            foreach (var (rule, keys) in reference)
            {
                AssertKeys(keys, Beta.ActiveMatches(rule).Keys, $"{context}, Rete, {rule}");
                AssertKeys(keys, _treat.ActiveMatches(rule).Keys, $"{context}, TREAT, {rule}");
                expected.UnionWith(keys.Select(key => $"{rule}:{key}"));
            }

            AssertKeys(expected, Keys(Beta.AllActive()), $"{context}, все активации Rete");
            foreach (var match in Beta.AllActive())
            {
                Assert.Equal(match.Key, Match.MakeKey(match.Vars));
                Assert.True(match.Support.IsSupersetOf(match.Vars.Values));
                Assert.All(match.Support, id => Assert.True(_memory.IsActive(id), $"{context}, неактивная опора {id}"));
            }
            AssertKeys(expected.Except(_before), Keys(beta.Activated), $"{context}, новые Rete");
            AssertKeys(expected.Except(_before), Keys(treat.Activated), $"{context}, новые TREAT");
            AssertKeys(_before.Except(expected), Keys(beta.Retracted), $"{context}, снятые Rete");
            AssertKeys(_before.Except(expected), Keys(treat.Retracted), $"{context}, снятые TREAT");
            _before = expected;
            return beta;
        }
    }
}
