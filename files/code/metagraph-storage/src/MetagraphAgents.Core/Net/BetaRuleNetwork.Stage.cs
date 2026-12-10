namespace MetagraphAgents.Net;

public sealed partial class BetaRuleNetwork
{
    private readonly record struct Step(AlphaMemory Memory, int FirstSlot, int? SecondSlot,
        int? IntroducedSlot, bool Distinct);

    // For a vertex, First is the element ID. For an edge, First and Second are its directed endpoints.
    private readonly record struct Fact(string Id, string First, string? Second);
    private readonly record struct JoinKey(string First, string? Second = null);

    private sealed class RightFact(Fact fact)
    {
        public Fact Fact { get; } = fact;
        public HashSet<Token>? Outputs;
    }

    private sealed class LeftToken(Token token, JoinKey key)
    {
        public Token Token { get; } = token;
        public JoinKey Key { get; } = key;
        public HashSet<Token>? Outputs;
    }

    private sealed class Token(LeftToken? left, RightFact right, string[] vertices)
    {
        public LeftToken? Left { get; } = left;
        public Token? Previous => Left?.Token;
        public int Depth { get; } = (left?.Token.Depth ?? -1) + 1;
        public RightFact Right { get; } = right;
        public string[] Vertices { get; } = vertices;
    }

    private sealed class Stage(BetaRuleNetwork owner, Stage? parent, Step step)
    {
        private readonly Dictionary<string, RightFact> _right = new();
        private readonly Dictionary<JoinKey, HashSet<RightFact>> _rightByKey = new();
        private readonly Dictionary<Token, LeftToken> _left = new();
        private readonly Dictionary<JoinKey, HashSet<LeftToken>> _leftByKey = new();

        public Stage? Parent { get; } = parent;
        public Step Step { get; } = step;
        public Dictionary<Step, Stage> Children { get; } = new();
        public List<Terminal> Terminals { get; } = new();
        public HashSet<Token> Tokens { get; } = new();

        public void Seed(Batch batch)
        {
            if (Parent is not null)
                foreach (var token in Parent.Tokens) AddLeft(batch, token);
            foreach (var id in Step.Memory.Members)
            {
                var edge = Step.SecondSlot is not null ? owner.Memory.Edge(id) : null;
                if (FactFor(Step.Memory, id, edge) is { } fact) AddRight(batch, fact);
            }
        }

        public bool NeedsNewEndpoints(Fact fact)
        {
            if (Step.SecondSlot is null) return false;
            if (_right.TryGetValue(fact.Id, out var existing)) return existing.Fact != fact;
            return Accepts(fact);
        }

        public void AddRight(Batch batch, Fact fact)
        {
            if (!Accepts(fact) || _right.ContainsKey(fact.Id)) return;
            var right = new RightFact(fact);
            _right.Add(fact.Id, right);
            if (Parent is null)
            {
                Join(batch, null, right);
                return;
            }
            var key = RightKey(fact);
            Index(_rightByKey, key, right);
            if (_leftByKey.TryGetValue(key, out var matches))
                foreach (var left in matches) Join(batch, left, right);
        }

        public void RemoveRight(Batch batch, string id)
        {
            if (!_right.Remove(id, out var right)) return;
            if (Parent is not null) Unindex(_rightByKey, RightKey(right.Fact), right);
            if (right.Outputs is not null)
                foreach (var token in right.Outputs.ToArray()) RemoveToken(batch, token);
        }

        private void AddLeft(Batch batch, Token previous)
        {
            var key = LeftKey(previous);
            var left = new LeftToken(previous, key);
            _left.Add(previous, left);
            Index(_leftByKey, key, left);
            if (_rightByKey.TryGetValue(key, out var matches))
                foreach (var right in matches) Join(batch, left, right);
        }

        private void RemoveLeft(Batch batch, Token previous)
        {
            var left = _left[previous];
            _left.Remove(previous);
            Unindex(_leftByKey, left.Key, left);
            if (left.Outputs is not null)
                foreach (var token in left.Outputs.ToArray()) RemoveToken(batch, token);
        }

        private bool Accepts(Fact fact) =>
            Step.SecondSlot != Step.FirstSlot || fact.First == fact.Second;

        private JoinKey LeftKey(Token token)
        {
            if (Step.SecondSlot is not int second) return new JoinKey(token.Vertices[Step.FirstSlot]);
            if (Step.IntroducedSlot == Step.FirstSlot) return new JoinKey(token.Vertices[second]);
            if (Step.IntroducedSlot == second) return new JoinKey(token.Vertices[Step.FirstSlot]);
            return new JoinKey(token.Vertices[Step.FirstSlot], token.Vertices[second]);
        }

        private JoinKey RightKey(Fact fact)
        {
            if (Step.SecondSlot is null) return new JoinKey(fact.First);
            if (Step.IntroducedSlot == Step.FirstSlot) return new JoinKey(fact.Second!);
            if (Step.IntroducedSlot == Step.SecondSlot) return new JoinKey(fact.First);
            return new JoinKey(fact.First, fact.Second);
        }

        private void Join(Batch batch, LeftToken? left, RightFact right)
        {
            if (Parent is not null) owner.Metrics.JoinChecks++;
            var vertices = left?.Token.Vertices ?? [];
            if (Step.IntroducedSlot is int slot)
            {
                var id = slot == Step.FirstSlot ? right.Fact.First : right.Fact.Second!;
                if (Step.Distinct && vertices.Contains(id, StringComparer.Ordinal)) return;
                var expanded = new string[slot + 1];
                vertices.CopyTo(expanded, 0);
                expanded[slot] = id;
                vertices = expanded;
            }
            var token = new Token(left, right, vertices);
            Tokens.Add(token);
            (right.Outputs ??= new()).Add(token);
            if (left is not null) (left.Outputs ??= new()).Add(token);
            owner.BetaTokenCount++;
            foreach (var terminal in Terminals) terminal.Add(batch, token);
            foreach (var child in Children.Values) child.AddLeft(batch, token);
        }

        private void RemoveToken(Batch batch, Token token)
        {
            foreach (var terminal in Terminals) terminal.Remove(batch, token);
            foreach (var child in Children.Values) child.RemoveLeft(batch, token);
            Tokens.Remove(token);
            token.Right.Outputs!.Remove(token);
            token.Left?.Outputs!.Remove(token);
            owner.BetaTokenCount--;
        }

        private static void Index<T>(Dictionary<JoinKey, HashSet<T>> index, JoinKey key, T value)
        {
            if (!index.TryGetValue(key, out var entries)) index.Add(key, entries = new());
            entries.Add(value);
        }

        private static void Unindex<T>(Dictionary<JoinKey, HashSet<T>> index, JoinKey key, T value)
        {
            var entries = index[key];
            entries.Remove(value);
            if (entries.Count == 0) index.Remove(key);
        }
    }
}
