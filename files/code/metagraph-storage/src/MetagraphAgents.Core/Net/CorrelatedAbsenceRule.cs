using MetagraphAgents.Rules;

namespace MetagraphAgents.Net;

/// <summary>
/// Experimental negative join for a single not-block correlated on one outer vertex.
/// Two positive terminals feed its left (candidate) and right (blocker) inputs.
/// All changes are published at commit boundaries.
/// </summary>
public sealed class CorrelatedAbsenceRule
{
    private const string Candidate = "candidate", Blocker = "blocker";
    private readonly BetaRuleNetwork _network;
    private readonly string _outer;
    private readonly Dictionary<string, HashSet<string>> _left = new();
    private readonly Dictionary<string, int> _right = new();
    private readonly HashSet<string> _active = new();

    public CorrelatedAbsenceRule(WorkingMemory memory, AgentDef agent, RuleDef rule)
    {
        var pattern = rule.Pattern;
        if (pattern.Nots.Count != 1)
            throw new NotSupportedException("A single correlated not-block is required.");
        var negative = pattern.Nots[0];
        var local = negative.Nodes.Select(n => n.Name).ToHashSet();
        var outer = negative.Links.SelectMany(link => new[] { link.From, link.To })
            .Where(name => !local.Contains(name)).Distinct().ToArray();
        if (outer.Length != 1 || negative.Joins.Count != 0)
            throw new NotSupportedException("The not-block must reference exactly one outer vertex through edges.");
        _outer = outer[0];
        var sharedNode = pattern.Nodes.Single(n => n.Name == _outer);
        var left = rule with { Pattern = pattern with { Nots = [] } };
        var right = rule with { Pattern = new Pattern([sharedNode, .. negative.Nodes], negative.Links, [], []) };

        _network = new BetaRuleNetwork(memory);
        var leftRule = _network.Compile(Candidate, "absence", agent, left, 0, agent.ScopeRoots);
        var rightRule = _network.Compile(Blocker, "absence", agent, right, 1, agent.ScopeRoots);
        Update(_network.FillNew([leftRule, rightRule]));
    }

    public IReadOnlySet<string> ActiveKeys => _active;
    public int CandidateCount => _network.ActiveMatches(Candidate).Count;
    public int BlockerCount => _network.ActiveMatches(Blocker).Count;

    public void Apply(CommitChange change) => Update(_network.Apply(change));

    private void Update(NetworkDelta delta)
    {
        var changedBlockers = new Dictionary<string, int>();
        foreach (var m in delta.Retracted)
        {
            var id = m.Vars[_outer];
            if (m.RuleId == Blocker)
                changedBlockers[id] = changedBlockers.GetValueOrDefault(id) - 1;
            else
            {
                var candidates = _left[id];
                candidates.Remove(m.Key);
                if (candidates.Count == 0) _left.Remove(id);
                _active.Remove(m.Key);
            }
        }
        foreach (var m in delta.Activated)
        {
            var id = m.Vars[_outer];
            if (m.RuleId == Blocker)
                changedBlockers[id] = changedBlockers.GetValueOrDefault(id) + 1;
            else
            {
                if (!_left.TryGetValue(id, out var candidates)) _left[id] = candidates = new();
                candidates.Add(m.Key);
                if (!_right.ContainsKey(id)) _active.Add(m.Key);
            }
        }
        foreach (var (id, diff) in changedBlockers)
        {
            var before = _right.GetValueOrDefault(id);
            var after = before + diff;
            if (after == 0) _right.Remove(id);
            else _right[id] = after;
            if (!_left.TryGetValue(id, out var candidates)) continue;
            if (before == 0 && after > 0) _active.ExceptWith(candidates);
            if (before > 0 && after == 0) _active.UnionWith(candidates);
        }
    }
}
