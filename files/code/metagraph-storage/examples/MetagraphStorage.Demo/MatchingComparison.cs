using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Demo;

internal static class MatchingComparison
{
    private const int Warmup = 30;
    private const int Samples = 120;
    private const int Seed = 7;

    public static void Run(TextWriter output)
    {
        output.WriteLine("scenario,mode,rules,vertices,edges,seed,warmup,changes,p50_ms,p95_ms,avg_rules_selected,verified");
        Compare(output, "distributed", RuleParser.ParseAgent(DemoAgents.Generated()),
            Enumerable.Range(0, 50).Select(i => $"T{i}").ToArray(), ["a0", "a1", "a2", "a3"], high: 29, connected: false);
        Compare(output, "shared_type_edges", LinkedAgent(),
            Enumerable.Repeat("Asset", 12).ToArray(), ["score"], high: 999, connected: true);
    }

    private static AgentDef LinkedAgent()
    {
        var rules = Enumerable.Range(0, 1000).Select(threshold => new RuleDef(
            $"Asset score >= {threshold}", 0,
            new Pattern(
                [new NodeVar("?asset", "Asset", [new Cond("score", ">=", Value.Int(threshold))]), new NodeVar("?group", "Group", [])],
                [new LinkVar(null, LinkVar.Edge, "?asset", "?group", [])], [], []),
            [new RuleOp(OpNames.SetAttr, Element: "?asset", Name: "matched", Value: Expr.Lit(Value.Bool(true)))], "")).ToArray();
        return new AgentDef("Shared type and edges", AgentDef.Direct, true, rules, "");
    }

    private static void Compare(TextWriter output, string scenario, AgentDef agent,
        string[] types, string[] attributes, int high, bool connected)
    {
        var memory = new WorkingMemory();
        Populate(memory, types, attributes, connected);
        var incremental = new RuleNetwork(memory);
        var fullAlpha = new AlphaNetwork();
        var fullMatcher = new Matcher(memory, new NetworkMetrics());
        var incrementalRules = new List<CompiledRule>(agent.Rules.Count);
        var fullRules = new List<CompiledRule>(agent.Rules.Count);
        for (var i = 0; i < agent.Rules.Count; i++)
        {
            var id = i.ToString(CultureInfo.InvariantCulture);
            var rule = agent.Rules[i];
            incrementalRules.Add(incremental.Compile(id, "benchmark", agent, rule, i));
            fullRules.Add(CompiledRule.Compile(id, "benchmark", agent, rule, i, fullAlpha));
        }
        incremental.FillNew(incrementalRules);
        fullAlpha.Fill(memory.Elements);

        var random = new Random(Seed);
        var raised = new bool[types.Length, attributes.Length];
        var incrementalTimes = new double[Samples];
        var fullTimes = new double[Samples];
        var selectedRules = 0L;
        for (var step = 0; step < Warmup + Samples; step++)
        {
            var vertex = random.Next(types.Length);
            var attribute = random.Next(attributes.Length);
            var item = VertexId(vertex);
            raised[vertex, attribute] = !raised[vertex, attribute];
            var change = memory.Apply(step + 1, [Attribute(item, attributes[attribute], Value.Int(raised[vertex, attribute] ? high : 0), step + 1)]);

            var before = incremental.Metrics.AffectedRules;
            double incrementalMs;
            (double Ms, HashSet<(string Rule, string Key)> Matches) full;
            // Both modes see exactly the same state. Alternate order to distribute cache effects.
            if (step % 2 == 0)
            {
                incrementalMs = TimeIncremental(change);
                full = TimeFull(item);
            }
            else
            {
                full = TimeFull(item);
                incrementalMs = TimeIncremental(change);
            }

            var expected = full.Matches;
            if (!expected.SetEquals(incremental.AllActive().Select(match => (match.RuleId, match.Key))))
                throw new InvalidOperationException($"Сопоставление разошлось в сценарии {scenario} после изменения {step + 1}.");

            if (step < Warmup) continue;
            var sample = step - Warmup;
            incrementalTimes[sample] = incrementalMs;
            fullTimes[sample] = full.Ms;
            selectedRules += incremental.Metrics.AffectedRules - before;
        }

        var edges = connected ? types.Length : 0;
        var vertices = types.Length + (connected ? 1 : 0);
        Print("incremental", incrementalTimes, (double)selectedRules / Samples);
        Print("full_with_alpha", fullTimes, fullRules.Count);

        double TimeIncremental(CommitChange change)
        {
            var start = Stopwatch.GetTimestamp();
            incremental.Apply(change);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        (double Ms, HashSet<(string Rule, string Key)> Matches) TimeFull(string id)
        {
            var start = Stopwatch.GetTimestamp();
            fullAlpha.Update(id, memory.Get(id));
            var matches = new HashSet<(string, string)>();
            foreach (var rule in fullRules)
            {
                if (!rule.IsActive) continue;
                foreach (var match in fullMatcher.FindAll(rule))
                    if (rule.Negatives.Count == 0 || fullMatcher.FindBlocker(rule, match) is null)
                        matches.Add((rule.Id, match.Key));
            }
            return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, matches);
        }

        void Print(string mode, double[] times, double averageRules)
        {
            Array.Sort(times);
            double Percentile(double percentile) => times[(int)Math.Ceiling(times.Length * percentile) - 1];
            output.WriteLine(FormattableString.Invariant(
                $"{scenario},{mode},{agent.Rules.Count},{vertices},{edges},{Seed},{Warmup},{Samples},{Percentile(0.50):F4},{Percentile(0.95):F4},{averageRules:F2},{Warmup + Samples}"));
        }
    }

    private static void Populate(WorkingMemory memory, string[] types, string[] attributes, bool connected)
    {
        var events = new List<OutboxEvent>();
        const string group = "group";
        if (connected)
        {
            events.Add(Event("ElementAdded", new { id = group, kind = "vertex" }));
            events.Add(Attribute(group, "type_name", Value.Str("Group"), system: true));
        }
        for (var i = 0; i < types.Length; i++)
        {
            var id = VertexId(i);
            events.Add(Event("ElementAdded", new { id, kind = "vertex" }));
            events.Add(Attribute(id, "type_name", Value.Str(types[i]), system: true));
            foreach (var attr in attributes) events.Add(Attribute(id, attr, Value.Int(0)));
            if (!connected) continue;
            var edge = $"edge-{i}";
            events.Add(Event("ElementAdded", new { id = edge, kind = "edge" }));
            events.Add(Event("LinkAdded", new { id1 = edge, id2 = id, linktype = LinkTypes.EdgeSource }));
            events.Add(Event("LinkAdded", new { id1 = edge, id2 = group, linktype = LinkTypes.EdgeTarget }));
        }
        memory.Apply(0, events);
    }

    private static string VertexId(int index) => $"vertex-{index}";

    private static OutboxEvent Attribute(string id, string name, Value value, long seq = 0, bool system = false) =>
        Event("AttributeChanged", new { element = id, name, system, @new = value }, seq);

    private static OutboxEvent Event(string kind, object payload, long seq = 0) =>
        new(seq, seq, DateTime.UnixEpoch, kind, "user", "benchmark", null, 0, JsonSerializer.SerializeToElement(payload));
}
