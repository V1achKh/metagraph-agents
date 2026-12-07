using System.Text.Json;
using MetagraphStorage;

namespace MetagraphAgents.Rules;

/// <summary>
/// Разбор JSON-описания агента и правила (формат раздела 12.3) и проверка ограничений MVP:
/// связный шаблон, до 6 переменных, только чёткие условия, ссылки только на объявленные переменные.
/// </summary>
public static class RuleParser
{
    public const int MaxVariables = 6;
    private static readonly string[] CondOps = ["=", "!=", "<", "<=", ">", ">=", "exists", "missing"];

    public static AgentDef ParseAgent(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement.Clone(); }
        catch (JsonException e) { throw new RuleException($"некорректный JSON: {e.Message}"); }
        var name = Str(root, "name") ?? throw new RuleException("у агента нет name");
        var mode = Str(root, "mode") ?? AgentDef.Direct;
        if (mode is not (AgentDef.Direct or AgentDef.Proposal)) throw new RuleException($"mode: direct|proposal, получено {mode}");
        var enabled = !root.TryGetProperty("enabled", out var en) || en.GetBoolean();
        if (!root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            throw new RuleException("у агента нет массива rules");
        var list = new List<RuleDef>();
        var i = 0;
        foreach (var r in rules.EnumerateArray()) list.Add(ParseRule(r, $"{name}/правило {++i}"));
        var scope = new List<string>();
        if (root.TryGetProperty("scope", out var sc))
        {
            if (sc.ValueKind != JsonValueKind.Array) throw new RuleException("scope: массив id корневых метавершин");
            foreach (var x in sc.EnumerateArray())
                scope.Add(x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out var g) ? g.ToString()
                    : throw new RuleException($"scope: ожидался id элемента (UUID), получено {x.GetRawText()}"));
        }
        var system = root.TryGetProperty("system", out var sy) && sy.ValueKind == JsonValueKind.True;
        return new AgentDef(name, mode, enabled, list, root.GetRawText(), scope.Distinct().ToList(), system);
    }

    public static RuleDef ParseRule(string json) => ParseRule(JsonDocument.Parse(json).RootElement.Clone(), "правило");

    public static RuleDef ParseRule(JsonElement r, string defaultName)
    {
        var name = Str(r, "name") ?? defaultName;
        var ctx = $"правило '{name}'";
        var salience = r.TryGetProperty("salience", out var s) ? s.GetInt32() : 0;
        if (!r.TryGetProperty("pattern", out var p)) throw new RuleException($"{ctx}: нет pattern");
        var pattern = ParsePattern(p, ctx);
        var ops = new List<RuleOp>();
        if (!r.TryGetProperty("ops", out var o) || o.ValueKind != JsonValueKind.Array || o.GetArrayLength() == 0)
            throw new RuleException($"{ctx}: нет ops");
        foreach (var op in o.EnumerateArray()) ops.Add(ParseOp(op, ctx));
        var def = new RuleDef(name, salience, pattern, ops, r.GetRawText());
        Validate(def);
        return def;
    }

    // ------------------------------------------------------------------ шаблон
    private static Pattern ParsePattern(JsonElement p, string ctx)
    {
        var (nodes, links, joins) = ParseBlock(p, ctx);
        var nots = new List<NegBlock>();
        if (p.TryGetProperty("not", out var n))
            foreach (var b in n.EnumerateArray())
            {
                var (nn, nl, nj) = ParseBlock(b, ctx + " (not)");
                nots.Add(new NegBlock(nn, nl, nj));
            }
        var distinct = p.TryGetProperty("distinct", out var d) && d.ValueKind == JsonValueKind.True;
        return new Pattern(nodes, links, joins, nots, distinct);
    }

    private static (List<NodeVar>, List<LinkVar>, List<JoinCond>) ParseBlock(JsonElement b, string ctx)
    {
        var nodes = new List<NodeVar>();
        var links = new List<LinkVar>();
        var joins = new List<JoinCond>();
        if (b.TryGetProperty("nodes", out var ns))
            foreach (var n in ns.EnumerateArray())
                nodes.Add(new NodeVar(Var(Str(n, "var"), ctx), Str(n, "type_name"), ParseConds(n, ctx)));
        if (b.TryGetProperty("links", out var ls))
            foreach (var l in ls.EnumerateArray())
            {
                var kind = Str(l, "kind") ?? LinkVar.Edge;
                if (kind is not (LinkVar.Edge or LinkVar.Include)) throw new RuleException($"{ctx}: kind связи: edge|include, получено {kind}");
                var name = Str(l, "var");
                links.Add(new LinkVar(name is null ? null : Var(name, ctx), kind, Var(Str(l, "from"), ctx), Var(Str(l, "to"), ctx),
                    ParseConds(l, ctx), Str(l, "type_name")));
            }
        if (b.TryGetProperty("join", out var js))
            foreach (var j in js.EnumerateArray())
            {
                if (j.GetArrayLength() != 3) throw new RuleException($"{ctx}: join — тройка [\"?a.attr\", op, \"?b.attr\"]");
                var (lv, la) = VarAttr(j[0].GetString(), ctx);
                var op = NormOp(j[1].GetString(), ctx);
                var (rv, ra) = VarAttr(j[2].GetString(), ctx);
                if (op is "exists" or "missing") throw new RuleException($"{ctx}: в join нужен оператор сравнения");
                joins.Add(new JoinCond(lv, la, op, rv, ra));
            }
        return (nodes, links, joins);
    }

    private static List<Cond> ParseConds(JsonElement e, string ctx)
    {
        var res = new List<Cond>();
        if (!e.TryGetProperty("where", out var w)) return res;
        foreach (var c in w.EnumerateArray())
        {
            var attr = c[0].GetString() ?? throw new RuleException($"{ctx}: пустое имя атрибута в where");
            var op = NormOp(c[1].GetString(), ctx);
            if (op is "exists" or "missing") { res.Add(new Cond(attr, op, null)); continue; }
            if (c.GetArrayLength() != 3) throw new RuleException($"{ctx}: условие {attr} {op} без значения");
            res.Add(new Cond(attr, op, JsonValue(c[2], ctx)));
        }
        return res;
    }

    private static string NormOp(string? op, string ctx)
    {
        op = op switch { "≠" => "!=", "≤" => "<=", "≥" => ">=", "==" => "=", _ => op };
        return op is not null && CondOps.Contains(op) ? op : throw new RuleException($"{ctx}: неизвестный оператор '{op}'");
    }

    internal static Value JsonValue(JsonElement v, string ctx) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var n) ? Value.Int(n) : Value.Float(v.GetDouble()),
        JsonValueKind.String => Value.Str(v.GetString()!),
        JsonValueKind.True => Value.Bool(true),
        JsonValueKind.False => Value.Bool(false),
        _ => throw new RuleException($"{ctx}: неподдерживаемое значение {v.GetRawText()}"),
    };

    private static string Var(string? s, string ctx)
    {
        if (s is null || s.Length < 2 || s[0] != '?' || s.Contains('.'))
            throw new RuleException($"{ctx}: имя переменной должно иметь вид ?имя, получено '{s}'");
        return s;
    }

    private static (string, string) VarAttr(string? s, string ctx)
    {
        var dot = s?.IndexOf('.') ?? -1;
        if (s is null || dot < 0) throw new RuleException($"{ctx}: ожидалось ?переменная.атрибут, получено '{s}'");
        return (Var(s[..dot], ctx), s[(dot + 1)..]);
    }

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ------------------------------------------------------------------ консеквент
    private static RuleOp ParseOp(JsonElement o, string ctx)
    {
        var op = Str(o, "op") ?? throw new RuleException($"{ctx}: у операции нет op");
        if (!OpNames.All.Contains(op)) throw new RuleException($"{ctx}: неизвестная операция '{op}' (есть: {string.Join(", ", OpNames.All)})");
        Dictionary<string, Expr>? attrs = null;
        if (o.TryGetProperty("attrs", out var a))
        {
            attrs = new();
            foreach (var kv in a.EnumerateObject()) attrs[kv.Name] = ParseExpr(kv.Value, ctx);
        }
        return new RuleOp(op, Str(o, "as"), Str(o, "type_name"), attrs, Str(o, "from"), Str(o, "to"), Str(o, "element"),
            Str(o, "name"), o.TryGetProperty("value", out var v) ? ParseExpr(v, ctx) : null, Str(o, "parent"), Str(o, "child"));
    }

    private static Expr ParseExpr(JsonElement v, string ctx)
    {
        if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s && s[0] == '?')
        {
            var dot = s.IndexOf('.');
            return dot < 0 ? new Expr(null, s, null) : new Expr(null, s[..dot], s[(dot + 1)..]);
        }
        return Expr.Lit(JsonValue(v, ctx));
    }

    // ------------------------------------------------------------------ проверки
    private static void Validate(RuleDef r)
    {
        var ctx = $"правило '{r.Name}'";
        var p = r.Pattern;
        if (p.Nodes.Count == 0) throw new RuleException($"{ctx}: в шаблоне нет ни одной вершины");
        var vars = new HashSet<string>();
        foreach (var n in p.Nodes) if (!vars.Add(n.Name)) throw new RuleException($"{ctx}: переменная {n.Name} объявлена дважды");
        foreach (var l in p.Links.Where(l => l.Name is not null)) if (!vars.Add(l.Name!)) throw new RuleException($"{ctx}: переменная {l.Name} объявлена дважды");
        if (vars.Count > MaxVariables) throw new RuleException($"{ctx}: переменных {vars.Count}, максимум {MaxVariables} (раздел 12.3)");
        var nodeVars = p.Nodes.Select(n => n.Name).ToHashSet();
        foreach (var l in p.Links)
        {
            if (!nodeVars.Contains(l.From) || !nodeVars.Contains(l.To))
                throw new RuleException($"{ctx}: связь {l.From} -> {l.To}: переменная не объявлена среди nodes");
            if (l.Kind == LinkVar.Include && (l.Where.Count > 0 || l.Name is not null))
                throw new RuleException($"{ctx}: у вложенности нет атрибутов и переменной");
        }
        CheckConnected(p.Nodes.Select(n => n.Name), p.Links, ctx);
        foreach (var j in p.Joins) CheckJoin(j, nodeVars, ctx);
        foreach (var neg in p.Nots)
        {
            var negVars = new HashSet<string>();
            foreach (var n in neg.Nodes)
                if (vars.Contains(n.Name) || !negVars.Add(n.Name)) throw new RuleException($"{ctx}: переменная {n.Name} в not уже объявлена");
            var all = nodeVars.Concat(negVars).ToHashSet();
            foreach (var l in neg.Links)
                if (!all.Contains(l.From) || !all.Contains(l.To)) throw new RuleException($"{ctx}: связь в not ссылается на неизвестную переменную");
            foreach (var j in neg.Joins) CheckJoin(j, all, ctx);
            if (neg.Nodes.Count == 0 && neg.Links.Count == 0) throw new RuleException($"{ctx}: пустой not");
            if (neg.Links.Count == 0 || !neg.Links.Any(l => nodeVars.Contains(l.From) || nodeVars.Contains(l.To)))
                throw new RuleException($"{ctx}: not должен быть связан с основным шаблоном");
            // каждая переменная блока достижима от внешних переменных
            var reach = new HashSet<string>(nodeVars);
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var l in neg.Links)
                    if (reach.Contains(l.From) ^ reach.Contains(l.To)) { reach.Add(reach.Contains(l.From) ? l.To : l.From); changed = true; }
            }
            if (negVars.Any(v => !reach.Contains(v))) throw new RuleException($"{ctx}: в not есть переменная, не связанная с шаблоном");
        }
        // консеквент: ссылки только на объявленные переменные или на `as` предыдущих операций
        var known = new HashSet<string>(vars);
        foreach (var op in r.Ops)
        {
            void Need(string? v, string what)
            {
                if (v is null || !known.Contains(v)) throw new RuleException($"{ctx}: операция {op.Op}: {what} '{v}' не объявлена");
            }
            void NeedExpr(Expr? e) { if (e is { IsLiteral: false }) Need(e.Var, "переменная"); }
            switch (op.Op)
            {
                case OpNames.CreateElement: foreach (var e in op.Attrs?.Values ?? []) NeedExpr(e); break;
                case OpNames.CreateEdge: Need(op.From, "from"); Need(op.To, "to"); foreach (var e in op.Attrs?.Values ?? []) NeedExpr(e); break;
                case OpNames.Include: Need(op.Parent, "parent"); Need(op.Child, "child"); break;
                case OpNames.SetAttr:
                    Need(op.Element, "element");
                    if (op.Name is null || op.Value is null) throw new RuleException($"{ctx}: set_attr требует name и value");
                    NeedExpr(op.Value); break;
                default: Need(op.Element, "element"); break;
            }
            if (op.As is not null)
            {
                if (op.Op is not (OpNames.CreateElement or OpNames.CreateEdge)) throw new RuleException($"{ctx}: as допустим только у create_*");
                if (op.As.Length < 2 || op.As[0] != '?' || !known.Add(op.As)) throw new RuleException($"{ctx}: as '{op.As}' некорректен или уже занят");
            }
        }
    }

    private static void CheckJoin(JoinCond j, ISet<string> vars, string ctx)
    {
        if (!vars.Contains(j.LeftVar) || !vars.Contains(j.RightVar)) throw new RuleException($"{ctx}: join ссылается на неизвестную переменную");
    }

    private static void CheckConnected(IEnumerable<string> nodeVars, IReadOnlyList<LinkVar> links, string ctx)
    {
        var all = nodeVars.ToList();
        var seen = new HashSet<string> { all[0] };
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var l in links)
                if (seen.Contains(l.From) ^ seen.Contains(l.To)) { seen.Add(seen.Contains(l.From) ? l.To : l.From); changed = true; }
        }
        if (seen.Count != all.Count) throw new RuleException($"{ctx}: шаблон должен быть связным (раздел 12.3): не достижимы {string.Join(", ", all.Where(v => !seen.Contains(v)))}");
    }
}
