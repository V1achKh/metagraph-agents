using System.Globalization;
using System.Text.Json;
using MetagraphAgents.Rules;
using MetagraphStorage;
using static MetagraphAgents.Demo.BenchmarkGraph;

namespace MetagraphAgents.Demo;

internal sealed class BenchmarkGraph
{
    public List<OutboxEvent> Snapshot { get; } = [];
    public int Vertices { get; private set; }
    public int Edges { get; private set; }

    public void AddVertex(string id, string type, params (string Name, Value Value)[] attributes)
    {
        Vertices++;
        Snapshot.Add(Event("ElementAdded", new { id, kind = "vertex" }));
        Snapshot.Add(Attribute(id, "type_name", Value.Str(type), system: true));
        foreach (var (name, value) in attributes)
            Snapshot.Add(Attribute(id, name, value));
    }

    public void AddEdge(string source, string target)
    {
        var id = $"edge-{Edges.ToString(CultureInfo.InvariantCulture)}";
        Edges++;
        Snapshot.Add(Event("ElementAdded", new { id, kind = "edge" }));
        Snapshot.Add(Event("LinkAdded", new { id1 = id, id2 = source, linktype = LinkTypes.EdgeSource }));
        Snapshot.Add(Event("LinkAdded", new { id1 = id, id2 = target, linktype = LinkTypes.EdgeTarget }));
    }

    public static OutboxEvent Attribute(string id, string name, Value value, long seq = 0, bool system = false) =>
        Event("AttributeChanged", new { element = id, name, system, @new = value }, seq);

    public static OutboxEvent Event(string kind, object payload, long seq = 0) =>
        new(seq, seq, DateTime.UnixEpoch, kind, "user", "benchmark", null, 0, JsonSerializer.SerializeToElement(payload));
}

internal sealed record BetaWorkload(string Name, AgentDef Agent, BenchmarkGraph Graph, OutboxEvent[] Updates);

internal static class BetaComparisonWorkloads
{
    public const int Seed = 7;

    public static IEnumerable<BetaWorkload> Create(int steps)
    {
        yield return Distributed(steps);
        yield return SharedTypeEdges(steps);
        yield return StablePath(steps);
        yield return ChurningPrefix(steps, eligibleTails: true);
        yield return ChurningPrefix(steps, eligibleTails: false);
    }

    private static BetaWorkload Distributed(int steps)
    {
        var graph = new BenchmarkGraph();
        var vertices = new List<string>();
        string[] names = ["a0", "a1", "a2", "a3"];
        var attrs = names.Select(name => (name, Value.Int(0))).ToArray();
        for (var index = 0; index < 50; index++)
        {
            var id = Id("vertex", index);
            graph.AddVertex(id, Id("T", index), attrs);
            vertices.Add(id);
        }
        return new BetaWorkload("distributed", RuleParser.ParseAgent(DemoAgents.Generated()), graph,
            ToggleAttributes(vertices, names, steps, Value.Int(0), Value.Int(29)));
    }

    private static BetaWorkload SharedTypeEdges(int steps)
    {
        var graph = new BenchmarkGraph();
        var assets = new List<string>();
        graph.AddVertex("group", "Group");
        for (var index = 0; index < 12; index++)
        {
            var asset = Id("vertex", index);
            graph.AddVertex(asset, "Asset", ("score", Value.Int(0)));
            graph.AddEdge(asset, "group");
            assets.Add(asset);
        }
        return new BetaWorkload("shared_type_edges", MatchingComparison.LinkedAgent(), graph,
            ToggleAttributes(assets, ["score"], steps, Value.Int(0), Value.Int(999)));
    }

    private static BetaWorkload StablePath(int steps)
    {
        var graph = new BenchmarkGraph();
        var tails = new List<string>();
        const int Rules = 24;
        for (var cluster = 0; cluster < 8; cluster++)
        {
            var root = Id("root", cluster);
            var hub = Id("hub", cluster);
            graph.AddVertex(root, "Root");
            graph.AddVertex(hub, "Hub");
            for (var track = 0; track < 3; track++)
            {
                var line = Id("line", cluster * 3 + track);
                var unit = Id("unit", cluster * 3 + track);
                graph.AddVertex(line, "Line");
                graph.AddVertex(unit, "Unit");
                graph.AddEdge(root, line);
                graph.AddEdge(line, unit);
                graph.AddEdge(unit, hub);
            }
            for (var target = 0; target < 4; target++)
            {
                var tail = Id("tail", cluster * 4 + target);
                graph.AddVertex(tail, "Tail", ("score", Value.Int(0)));
                graph.AddEdge(hub, tail);
                tails.Add(tail);
            }
        }
        var agent = PathAgent("Shared stable path", Rules, ["Root", "Line", "Unit", "Hub", "Tail"]);
        return new BetaWorkload("stable_path_volatile_tail", agent, graph,
            ToggleAttributes(tails, ["score"], steps, Value.Int(0), Value.Int(Rules)));
    }

    private static BetaWorkload ChurningPrefix(int steps, bool eligibleTails)
    {
        var graph = new BenchmarkGraph();
        var roots = new List<string>();
        const int Rules = 8;
        // The second profile keeps the same prefixes and updates while emptying every terminal alpha memory.
        var tailScore = Value.Int(eligibleTails ? Rules : 0);
        for (var cluster = 0; cluster < 4; cluster++)
        {
            var root = Id("root", cluster);
            graph.AddVertex(root, "Root", ("enabled", Value.Bool(true)));
            roots.Add(root);
            for (var branchIndex = 0; branchIndex < 8; branchIndex++)
            {
                var branch = Id("branch", cluster * 8 + branchIndex);
                graph.AddVertex(branch, "Branch");
                graph.AddEdge(root, branch);
                for (var unitIndex = 0; unitIndex < 4; unitIndex++)
                {
                    var unit = $"{branch}-{Id("unit", unitIndex)}";
                    graph.AddVertex(unit, "Unit");
                    graph.AddEdge(branch, unit);
                    for (var tailIndex = 0; tailIndex < 2; tailIndex++)
                    {
                        var tail = $"{unit}-{Id("tail", tailIndex)}";
                        graph.AddVertex(tail, "Tail", ("score", tailScore));
                        graph.AddEdge(unit, tail);
                    }
                }
            }
        }
        var agent = PathAgent("Churning prefix", Rules, ["Root", "Branch", "Unit", "Tail"],
            [new Cond("enabled", "=", Value.Bool(true))]);
        return new BetaWorkload(eligibleTails ? "churning_prefix_high_fanout" : "churning_prefix_empty_tail", agent, graph,
            ToggleAttributes(roots, ["enabled"], steps, Value.Bool(true), Value.Bool(false)));
    }

    private static AgentDef PathAgent(string name, int count, string[] types, IReadOnlyList<Cond>? firstConditions = null)
    {
        var vars = Enumerable.Range(0, types.Length).Select(index => Id("?v", index)).ToArray();
        var links = Enumerable.Range(1, vars.Length - 1)
            .Select(index => new LinkVar(null, LinkVar.Edge, vars[index - 1], vars[index], [])).ToArray();
        RuleDef MakeRule(int threshold)
        {
            var nodes = types.Select((type, index) => new NodeVar(vars[index], type, [])).ToArray();
            nodes[0] = nodes[0] with { Where = firstConditions ?? [] };
            nodes[^1] = nodes[^1] with { Where = [new Cond("score", ">=", Value.Int(threshold))] };
            return new RuleDef(Id("score-", threshold), 0, new Pattern(nodes, links, [], []),
                [new RuleOp(OpNames.SetAttr, Element: vars[0], Name: "matched", Value: Expr.Lit(Value.Bool(true)))], "");
        }
        return new AgentDef(name, AgentDef.Direct, true, Enumerable.Range(1, count).Select(MakeRule).ToArray(), "");
    }

    // Generate the complete stream once, then replay it without regenerating data in either mode.
    private static OutboxEvent[] ToggleAttributes(IReadOnlyList<string> vertices, string[] names, int steps, Value initial, Value toggled)
    {
        var random = new Random(Seed);
        var state = new bool[vertices.Count, names.Length];
        var updates = new OutboxEvent[steps];
        for (var index = 0; index < updates.Length; index++)
        {
            var vertex = random.Next(vertices.Count);
            var attr = random.Next(names.Length);
            state[vertex, attr] = !state[vertex, attr];
            updates[index] = Attribute(vertices[vertex], names[attr], state[vertex, attr] ? toggled : initial, index + 1);
        }
        return updates;
    }

    private static string Id(string prefix, int index) => prefix + index.ToString(CultureInfo.InvariantCulture);
}
