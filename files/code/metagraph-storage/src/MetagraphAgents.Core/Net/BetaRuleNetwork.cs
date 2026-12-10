using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>
/// Experimental Rete network for connected positive vertex and directed-edge patterns.
/// A batch is applied after its events have updated the working memory.
/// </summary>
public sealed partial class BetaRuleNetwork(WorkingMemory wm)
{
    private readonly Dictionary<string, CompiledRule> _rules = new();
    private readonly Dictionary<string, Terminal> _terminals = new();
    private readonly Dictionary<Step, Stage> _roots = new();
    private readonly Dictionary<AlphaMemory, HashSet<Stage>> _stagesByMemory = new();
    private static readonly IReadOnlyDictionary<string, Match> NoMatches = new Dictionary<string, Match>();

    public WorkingMemory Memory => wm;
    public AlphaNetwork Alpha { get; } = new();
    public NetworkMetrics Metrics { get; } = new();
    public IReadOnlyDictionary<string, CompiledRule> Rules => _rules;
    public int BetaNodeCount { get; private set; }
    public int BetaTokenCount { get; private set; }
    public int PeakBetaTokenCount { get; private set; }
    /// <summary>Tokens at stages continued by at least one other beta stage.</summary>
    public int BetaPartialTokenCount => _stagesByMemory.Values.SelectMany(stages => stages)
        .Where(stage => stage.Children.Count > 0).Sum(stage => stage.Tokens.Count);
    public int PositiveCount => _terminals.Values.Sum(terminal => terminal.Active.Count);

    public IReadOnlyDictionary<string, Match> ActiveMatches(string ruleId) =>
        _terminals.TryGetValue(ruleId, out var terminal) ? terminal.Active : NoMatches;

    public IEnumerable<Match> AllActive() => _terminals.Values.SelectMany(terminal => terminal.Active.Values);

    public CompiledRule Compile(string ruleId, string agentId, AgentDef agent, RuleDef def, int order,
        IReadOnlyList<string>? scope = null)
    {
        if (_rules.ContainsKey(ruleId)) throw new ArgumentException($"Rule '{ruleId}' is already registered.", nameof(ruleId));
        if ((scope ?? agent.ScopeRoots).Count > 0) throw new NotSupportedException("Beta rules do not support agent scope.");
        Validate(def.Pattern);
        var view = agent.System ? new AlphaView(system: true, scope: null) : AlphaView.Default;
        var rule = CompiledRule.Compile(ruleId, agentId, agent, def, order, Alpha, view);
        _rules.Add(ruleId, rule);
        RefreshMetrics();
        return rule;
    }

    public NetworkDelta FillNew(IReadOnlyCollection<CompiledRule> rules)
    {
        foreach (var rule in rules)
            if (!_rules.TryGetValue(rule.Id, out var registered) || !ReferenceEquals(rule, registered))
                throw new ArgumentException($"Rule '{rule.Id}' was not compiled by this beta network.", nameof(rules));

        if (Alpha.HasUnfilled) Alpha.Fill(wm.Elements);
        var batch = new Batch();
        foreach (var rule in rules)
        {
            if (_terminals.ContainsKey(rule.Id)) continue;
            var (steps, bindings) = Plan(rule);
            Stage? parent = null;
            foreach (var step in steps)
            {
                var siblings = parent?.Children ?? _roots;
                if (!siblings.TryGetValue(step, out var stage))
                {
                    stage = new Stage(this, parent, step);
                    siblings.Add(step, stage);
                    if (!_stagesByMemory.TryGetValue(step.Memory, out var subscribers))
                        _stagesByMemory.Add(step.Memory, subscribers = new());
                    subscribers.Add(stage);
                    BetaNodeCount++;
                    stage.Seed(batch);
                }
                parent = stage;
            }
            var last = parent!;
            var terminal = new Terminal(rule.Id, last, bindings);
            last.Terminals.Add(terminal);
            _terminals.Add(rule.Id, terminal);
            foreach (var token in last.Tokens) terminal.Add(batch, token);
        }
        return Finish(batch);
    }

    public NetworkDelta RemoveRule(string ruleId)
    {
        if (!_rules.Remove(ruleId)) return NetworkDelta.Empty;
        IReadOnlyList<Match> retracted = [];
        if (_terminals.Remove(ruleId, out var terminal))
        {
            retracted = terminal.Active.Values.ToList();
            terminal.Stage.Terminals.Remove(terminal);
            for (var stage = terminal.Stage; stage is { Children.Count: 0, Terminals.Count: 0 }; stage = stage.Parent)
            {
                (stage.Parent?.Children ?? _roots).Remove(stage.Step);
                var subscribers = _stagesByMemory[stage.Step.Memory];
                subscribers.Remove(stage);
                if (subscribers.Count == 0) _stagesByMemory.Remove(stage.Step.Memory);
                BetaNodeCount--;
                BetaTokenCount -= stage.Tokens.Count;
            }
        }
        Alpha.Release(ruleId);
        RefreshMetrics();
        return new NetworkDelta([], retracted);
    }

    public void Reset()
    {
        _rules.Clear();
        _terminals.Clear();
        _roots.Clear();
        _stagesByMemory.Clear();
        Alpha.Clear();
        BetaNodeCount = 0;
        BetaTokenCount = 0;
        PeakBetaTokenCount = 0;
        RefreshMetrics();
    }

    public NetworkDelta Apply(CommitChange change)
    {
        var edgeEndpoints = change.NewEdges.ToHashSet();
        var touched = change.Touched.ToHashSet();
        touched.UnionWith(edgeEndpoints);
        Metrics.Batches++;
        Metrics.TouchedElements += touched.Count;

        var visitedBefore = Alpha.NodesVisited;
        var affectedRules = new HashSet<string>();
        var leaving = new List<(Stage Stage, string Id)>();
        var entering = new List<(Stage Stage, Fact Fact)>();
        foreach (var id in touched)
        {
            var previous = edgeEndpoints.Contains(id) ? Alpha.MembershipOf(id) : null;
            var element = wm.Get(id);
            var (changes, now) = Alpha.Update(id, element);
            var edge = element?.Kind == AlphaSpec.Edge ? wm.Edge(id) : null;
            foreach (var update in changes)
            {
                affectedRules.UnionWith(update.Memory.RuleIds);
                if (!_stagesByMemory.TryGetValue(update.Memory, out var stages)) continue;
                var fact = update.Entered ? FactFor(update.Memory, id, edge) : null;
                foreach (var stage in stages)
                {
                    if (!update.Entered) leaving.Add((stage, id));
                    else if (fact is { } entered) entering.Add((stage, entered));
                }
            }

            if (edge is null || previous is null) continue;
            var linked = new Fact(id, edge.SourceId, edge.TargetId);
            foreach (var memory in now)
            {
                // A newly complete edge may have belonged to the alpha memory before its endpoints arrived.
                if (!previous.Contains(memory) || !_stagesByMemory.TryGetValue(memory, out var stages)) continue;
                foreach (var stage in stages)
                {
                    if (!stage.NeedsNewEndpoints(linked)) continue;
                    affectedRules.UnionWith(memory.RuleIds);
                    leaving.Add((stage, id));
                    entering.Add((stage, linked));
                }
            }
        }
        Metrics.AlphaNodesVisited += Alpha.NodesVisited - visitedBefore;
        Metrics.AffectedRules += affectedRules.Count;

        // All retractions precede insertions. Only net terminal changes leave the network.
        var batch = new Batch();
        foreach (var (stage, id) in leaving) stage.RemoveRight(batch, id);
        foreach (var (stage, fact) in entering) stage.AddRight(batch, fact);
        return Finish(batch);
    }

    private NetworkDelta Finish(Batch batch)
    {
        PeakBetaTokenCount = Math.Max(PeakBetaTokenCount, BetaTokenCount);
        var activated = new List<Match>();
        var retracted = new List<Match>();
        foreach (var ((terminal, key), before) in batch.Before)
        {
            var after = terminal.Active.GetValueOrDefault(key);
            if (before is null && after is not null) activated.Add(after);
            else if (before is not null && after is null) retracted.Add(before);
        }
        return new NetworkDelta(activated, retracted);
    }

    private void RefreshMetrics()
    {
        Metrics.TotalRules = _rules.Count;
        Metrics.AlphaNodes = Alpha.NodeCount;
        Metrics.AlphaMemories = Alpha.Memories.Count;
    }

    private static Fact? FactFor(AlphaMemory memory, string id, EdgeInfo? edge)
    {
        if (memory.Spec.Kind == AlphaSpec.Vertex) return new Fact(id, id, null);
        return edge is null ? null : new Fact(id, edge.SourceId, edge.TargetId);
    }
}
