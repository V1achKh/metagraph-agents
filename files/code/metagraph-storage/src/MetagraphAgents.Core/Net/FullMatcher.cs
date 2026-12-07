using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Net;

/// <summary>Правило для эталонного прогона: описание, область агента (корни) и видимость системных элементов.</summary>
public sealed record ReferenceRule(string RuleId, RuleDef Def, IReadOnlyList<string> Scope, bool System);

/// <summary>
/// Эталон для теста «сеть = полный прогон» (раздел 12.11): вычисляет активации шаблонов перебором по снимку
/// хранилища — без рабочей памяти, без альфа-сети и без обхода от изменения. Нарочно простой и независимый от
/// RuleNetwork: читает PostgreSQL, сам проверяет условия на элементы, сам считает область агента.
/// Общей с сетью остаётся только функция сравнения значений (CondEval).
/// </summary>
public static class FullMatcher
{
    /// <returns>ruleId → множество ключей активных совпадений</returns>
    public static async Task<Dictionary<string, HashSet<string>>> ComputeAsync(IGraphSnapshot snap, IEnumerable<ReferenceRule> rules)
    {
        var all = (await snap.ListElementsAsync()).Where(e => e.Active).ToDictionary(e => e.Id);
        var allEdges = (await snap.ListEdgesAsync()).Where(e => all.ContainsKey(e.EdgeId)).ToList();
        var incl = (await snap.ListInclusionsAsync()).ToHashSet();
        var result = new Dictionary<string, HashSet<string>>();
        foreach (var rule in rules)
        {
            // видимость: без системных элементов (если агенту не разрешено) и только внутри области агента
            var elems = all.Values.Where(e => rule.System || !e.SystemAttrs.Contains("kind")).ToDictionary(e => e.Id);
            if (rule.Scope.Count > 0)
            {
                var inScope = ScopeOf(rule.Scope, all, incl);
                var edgeEnds = allEdges.ToDictionary(e => e.EdgeId);
                elems = elems.Values.Where(e => inScope.Contains(e.Id) ||
                    (e.Kind == "edge" && edgeEnds.TryGetValue(e.Id, out var ed) && inScope.Contains(ed.SourceId) && inScope.Contains(ed.TargetId)))
                    .ToDictionary(e => e.Id);
            }
            var edges = allEdges.Where(e => elems.ContainsKey(e.EdgeId)).ToList();
            var p = rule.Def.Pattern;
            var keys = new HashSet<string>();
            foreach (var b in Solve(elems, edges, incl, p.Nodes, p.Links, p.Joins, new Dictionary<string, string>(), p.Distinct))
                if (p.Nots.All(n => !Solve(elems, edges, incl, n.Nodes, n.Links, n.Joins, b, false).Any()))
                    keys.Add(Match.MakeKey(b));
            result[rule.RuleId] = keys;
        }
        return result;
    }

    /// <summary>Корни и всё, что достижимо от них по активной вложенности.</summary>
    private static HashSet<string> ScopeOf(IReadOnlyList<string> roots, Dictionary<string, ElementInfo> active, HashSet<(string Parent, string Child)> incl)
    {
        var children = incl.GroupBy(x => x.Parent).ToDictionary(g => g.Key, g => g.Select(x => x.Child).ToList());
        var seen = new HashSet<string>();
        var stack = new Stack<string>(roots.Where(active.ContainsKey));
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id)) continue;
            foreach (var c in children.GetValueOrDefault(id) ?? []) stack.Push(c);
        }
        return seen;
    }

    private static bool Fits(ElementInfo e, string kind, string? typeName, IReadOnlyList<Cond> where) =>
        e.Kind == kind && (typeName is null || e.Get("type_name")?.Text == typeName) && where.All(c => CondEval.Test(e, c));

    private static IEnumerable<Dictionary<string, string>> Solve(
        Dictionary<string, ElementInfo> elems, List<EdgeInfo> edges, HashSet<(string, string)> incl,
        IReadOnlyList<NodeVar> nodes, IReadOnlyList<LinkVar> links, IReadOnlyList<JoinCond> joins,
        IReadOnlyDictionary<string, string> outer, bool distinct)
    {
        var cands = nodes.Select(n => elems.Values.Where(e => Fits(e, "vertex", n.TypeName, n.Where)).Select(e => e.Id).ToList()).ToList();
        var binding = new Dictionary<string, string>(outer);
        return AssignNodes(0);

        IEnumerable<Dictionary<string, string>> AssignNodes(int i)
        {
            if (i == nodes.Count)
            {
                foreach (var r in AssignLinks(0)) yield return r;
                yield break;
            }
            foreach (var id in cands[i])
            {
                binding[nodes[i].Name] = id;
                foreach (var r in AssignNodes(i + 1)) yield return r;
            }
            binding.Remove(nodes[i].Name);
        }

        IEnumerable<Dictionary<string, string>> AssignLinks(int k)
        {
            if (k == links.Count)
            {
                if (distinct && nodes.Select(n => binding[n.Name]).Distinct().Count() != nodes.Count) yield break;
                foreach (var j in joins)
                    if (!CondEval.TestJoin(j, elems[binding[j.LeftVar]], elems[binding[j.RightVar]])) yield break;
                yield return new Dictionary<string, string>(binding);
                yield break;
            }
            var l = links[k];
            var f = binding[l.From];
            var t = binding[l.To];
            if (l.Kind == LinkVar.Include)
            {
                if (incl.Contains((f, t)))
                    foreach (var r in AssignLinks(k + 1)) yield return r;
                yield break;
            }
            var ok = edges.Where(e => e.SourceId == f && e.TargetId == t && Fits(elems[e.EdgeId], "edge", l.EdgeTypeName, l.Where)).Select(e => e.EdgeId).ToList();
            if (l.Name is null)
            {
                if (ok.Count > 0) foreach (var r in AssignLinks(k + 1)) yield return r;
                yield break;
            }
            foreach (var e in ok)
            {
                binding[l.Name] = e;
                foreach (var r in AssignLinks(k + 1)) yield return r;
            }
            binding.Remove(l.Name);
        }
    }
}
