using MetagraphAgents.Rules;

namespace MetagraphAgents.Net;

public sealed partial class BetaRuleNetwork
{
    private readonly record struct Binding(string Name, int Slot, bool IsEdge = false);

    private static void Validate(Pattern pattern)
    {
        if (pattern.Nots.Count > 0) throw new NotSupportedException("Beta rules do not support not blocks.");
        if (pattern.Joins.Count > 0) throw new NotSupportedException("Beta rules do not support cross-attribute joins.");
        if (pattern.Links.Any(link => link.Kind != LinkVar.Edge))
            throw new NotSupportedException("Beta rules only support directed edge conditions.");
        if (pattern.Nodes.Count == 0) throw new NotSupportedException("Beta rules require at least one vertex condition.");

        var nodes = pattern.Nodes.Select(node => node.Name).ToHashSet();
        if (nodes.Count != pattern.Nodes.Count) throw new ArgumentException("Duplicate vertex variables.", nameof(pattern));
        var names = new HashSet<string>(nodes);
        foreach (var link in pattern.Links)
        {
            if (!nodes.Contains(link.From) || !nodes.Contains(link.To))
                throw new ArgumentException("An edge references an undeclared vertex variable.", nameof(pattern));
            if (link.Name is not null && !names.Add(link.Name))
                throw new ArgumentException("Duplicate edge variable.", nameof(pattern));
        }

        var reachable = new HashSet<string> { pattern.Nodes[0].Name };
        int previousCount;
        do
        {
            previousCount = reachable.Count;
            foreach (var link in pattern.Links)
            {
                if (reachable.Contains(link.From)) reachable.Add(link.To);
                else if (reachable.Contains(link.To)) reachable.Add(link.From);
            }
        } while (reachable.Count != previousCount);
        if (reachable.Count != nodes.Count) throw new NotSupportedException("Beta rules require a connected pattern.");
    }

    private static (List<Step> Steps, List<Binding> Bindings) Plan(CompiledRule rule)
    {
        // Slot numbers make identical prefixes shareable even when their variable names differ.
        var block = rule.Positive;
        var first = block.OwnNodes[0].Name;
        var bound = new Dictionary<string, int> { [first] = 0 };
        var steps = new List<Step> { new(block.NodeMem[first], 0, null, 0, false) };
        var bindings = new List<Binding> { new(first, 0) };
        var remaining = Enumerable.Range(0, block.Links.Count).ToList();
        while (remaining.Count > 0)
        {
            var next = remaining.FindIndex(index =>
                bound.ContainsKey(block.Links[index].From) || bound.ContainsKey(block.Links[index].To));
            var edgeIndex = remaining[next];
            remaining.RemoveAt(next);
            var link = block.Links[edgeIndex];
            string? added = null;
            if (!bound.ContainsKey(link.From)) added = link.From;
            else if (!bound.ContainsKey(link.To)) added = link.To;
            int? introduced = null;
            if (added is not null)
            {
                introduced = bound.Count;
                bound.Add(added, introduced.Value);
            }

            steps.Add(new Step(block.LinkMem[edgeIndex]!, bound[link.From], bound[link.To], introduced,
                introduced is not null && rule.Distinct));
            if (link.Name is not null) bindings.Add(new Binding(link.Name, steps.Count - 1, IsEdge: true));
            if (added is null) continue;

            steps.Add(new Step(block.NodeMem[added], introduced!.Value, null, null, false));
            bindings.Add(new Binding(added, introduced.Value));
        }
        return (steps, bindings);
    }

    private sealed class Batch
    {
        public Dictionary<(Terminal Terminal, string Key), Match?> Before { get; } = new();

        public void Touch(Terminal terminal, string key) =>
            Before.TryAdd((terminal, key), terminal.Active.GetValueOrDefault(key));
    }

    private sealed class Witnesses(Token token)
    {
        public Token Representative { get; private set; } = token;
        private HashSet<Token>? _alternatives;

        public void Add(Token alternative) => (_alternatives ??= new()).Add(alternative);

        public bool Remove(Token removed)
        {
            if (Representative != removed)
            {
                _alternatives!.Remove(removed);
                return true;
            }
            if (_alternatives is not { Count: > 0 }) return false;
            Representative = _alternatives.First();
            _alternatives.Remove(Representative);
            return true;
        }
    }

    private sealed class Terminal(string ruleId, Stage stage, IReadOnlyList<Binding> bindings)
    {
        private readonly Dictionary<string, Witnesses> _witnesses = new();
        public Stage Stage { get; } = stage;
        public Dictionary<string, Match> Active { get; } = new();

        public void Add(Batch batch, Token token)
        {
            var vars = Bind(token);
            var key = Match.MakeKey(vars);
            if (_witnesses.TryGetValue(key, out var existing))
            {
                existing.Add(token);
                return;
            }
            batch.Touch(this, key);
            _witnesses.Add(key, new Witnesses(token));
            Active.Add(key, CreateMatch(key, vars, token));
        }

        public void Remove(Batch batch, Token token)
        {
            var vars = Bind(token);
            var key = Match.MakeKey(vars);
            var witnesses = _witnesses[key];
            var wasRepresentative = witnesses.Representative == token;
            if (wasRepresentative) batch.Touch(this, key);
            if (!witnesses.Remove(token))
            {
                _witnesses.Remove(key);
                Active.Remove(key);
            }
            else if (wasRepresentative)
            {
                Active[key] = CreateMatch(key, Active[key].Vars, witnesses.Representative);
            }
        }

        private Dictionary<string, string> Bind(Token token)
        {
            var vars = new Dictionary<string, string>(bindings.Count);
            foreach (var binding in bindings)
            {
                if (binding.IsEdge)
                {
                    var edge = token;
                    while (edge.Depth > binding.Slot) edge = edge.Previous!;
                    vars.Add(binding.Name, edge.Right.Fact.Id);
                }
                else vars.Add(binding.Name, token.Vertices[binding.Slot]);
            }
            return vars;
        }

        private Match CreateMatch(string key, IReadOnlyDictionary<string, string> vars, Token token)
        {
            var support = new HashSet<string>();
            for (Token? current = token; current is not null; current = current.Previous)
                support.Add(current.Right.Fact.Id);
            return new Match(ruleId, key, vars, support);
        }
    }
}
