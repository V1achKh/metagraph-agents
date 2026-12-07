using System.Text.Json;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents;

public sealed record LoadedRule(string RuleId, RuleDef Def, int Order);
/// <param name="Scope">Корни области агента: концы активных рёбер «агент → корень» с kind=scope.</param>
public sealed record LoadedAgent(string AgentId, AgentDef Def, IReadOnlyList<LoadedRule> Rules, IReadOnlyList<string> Scope);

/// <summary>
/// Агент и правило как данные (раздел 12.2): описание разворачивается во фрагмент метаграфа и записывается
/// одним ChangeSet. Структура повторяет схему лекции:
///   агент (kind=agent) ⊃ правило (kind=rule); правило —e2→ антецедент (kind=pattern) —e3→ консеквент (kind=action);
///   агент —e4 (kind=scope)→ корневая метавершина области, с которой агент работает.
/// Внутри антецедента — элементы шаблона, внутри консеквента — операции по порядку.
/// Область читается из рёбер kind=scope: её можно менять, добавляя и отключая такие рёбра.
/// Источник истины при загрузке — системный атрибут def (исходный JSON правила): фрагмент нужен для чтения,
/// связывания и показа, а не для обратного восстановления.
/// </summary>
public static class AgentCatalog
{
    private const int MaxOps = ChangeSet.MaxOpsDefault;

    /// <summary>Создать агента из JSON-описания (аналог POST /agents). Большой агент режется на несколько ChangeSet
    /// (раздел 7.4: до 500 операций): сначала агент и первые правила, потом остальные правила вкладываются в него.</summary>
    public static async Task<string> CreateAgentAsync(IChangeSetSink writer, string agentJson, Author? author = null)
    {
        var agent = RuleParser.ParseAgent(agentJson);           // проверка ограничений MVP до записи
        var by = author ?? Author.System("agent-catalog");
        var head = new List<Operation>
        {
            new CreateElement
            {
                Alias = "$agent", Attrs = { ["name"] = agent.Name },
                SystemAttrs = { ["kind"] = "agent", ["enabled"] = agent.Enabled, ["mode"] = agent.Mode, ["def"] = agent.SourceJson },
            },
        };
        foreach (var root in agent.ScopeRoots)              // e4: агент → метаграф, над которым он работает
            head.Add(new CreateEdge { Source = "$agent", Target = root, SystemAttrs = { ["kind"] = "scope" } });
        var chunks = new List<List<Operation>> { head };
        for (var order = 0; order < agent.Rules.Count; order++)
        {
            var rule = agent.Rules[order];
            var ops = new List<Operation>();
            var r = $"$r{order}";
            ops.Add(new CreateElement
            {
                Alias = r, Attrs = { ["name"] = rule.Name },
                SystemAttrs = { ["kind"] = "rule", ["enabled"] = true, ["salience"] = rule.Salience, ["order"] = order, ["def"] = rule.SourceJson },
            });
            ops.Add(new Include { Parent = "$agent", Child = r });
            AddPattern(ops, r, rule, $"$p{order}");
            AddAction(ops, r, rule, $"$a{order}");
            if (ops.Count > MaxOps) throw new RuleException($"правило '{rule.Name}' слишком большое: {ops.Count} операций, максимум {MaxOps}");
            if (chunks[^1].Count + ops.Count > MaxOps) chunks.Add(new List<Operation>());
            chunks[^1].AddRange(ops);
        }
        string? agentId = null;
        foreach (var chunk in chunks)
        {
            var res = await writer.SubmitAsync(new ChangeSet
            {
                Author = by, Ops = agentId is null ? chunk : chunk.Select(o => Rebind(o, agentId)).ToList(),
                Source = "POST /agents", Reason = $"создание агента '{agent.Name}'",
            });
            agentId ??= res.Created["$agent"];
        }
        return agentId!;
    }

    // Во втором и далее ChangeSet агент уже существует: псевдоним $agent заменяется настоящим id.
    private static Operation Rebind(Operation o, string agentId) => o is Include i && i.Parent == "$agent" ? i with { Parent = agentId } : o;

    private static void AddPattern(List<Operation> ops, string rule, RuleDef def, string p)
    {
        ops.Add(new CreateElement { Alias = p, SystemAttrs = { ["kind"] = "pattern", ["distinct"] = def.Pattern.Distinct } });
        ops.Add(new CreateEdge { Source = rule, Target = p, SystemAttrs = { ["kind"] = "antecedent" } });
        var i = 0;
        foreach (var n in def.Pattern.Nodes)
        {
            var a = $"{p}n{i++}";
            ops.Add(new CreateElement { Alias = a, SystemAttrs = { ["kind"] = "pattern_node", ["var"] = n.Name, ["where"] = Json(n.Where) } });
            if (n.TypeName is not null) ops.Add(new SetAttr { Element = a, Name = "type_name_required", Value = n.TypeName, System = true });
            ops.Add(new Include { Parent = p, Child = a });
        }
        foreach (var l in def.Pattern.Links)
        {
            var a = $"{p}l{i++}";
            ops.Add(new CreateElement { Alias = a, SystemAttrs = { ["kind"] = "pattern_link", ["link_kind"] = l.Kind, ["from"] = l.From, ["to"] = l.To, ["where"] = Json(l.Where) } });
            ops.Add(new Include { Parent = p, Child = a });
        }
        foreach (var _ in def.Pattern.Nots)
        {
            var a = $"{p}x{i++}";
            ops.Add(new CreateElement { Alias = a, SystemAttrs = { ["kind"] = "pattern_not" } });
            ops.Add(new Include { Parent = p, Child = a });
        }
    }

    private static void AddAction(List<Operation> ops, string rule, RuleDef def, string a)
    {
        ops.Add(new CreateElement { Alias = a, SystemAttrs = { ["kind"] = "action" } });
        ops.Add(new CreateEdge { Source = rule, Target = a, SystemAttrs = { ["kind"] = "consequent" } });
        var i = 0;
        foreach (var op in def.Ops)
        {
            var o = $"{a}o{i}";
            ops.Add(new CreateElement { Alias = o, SystemAttrs = { ["kind"] = "op", ["op"] = op.Op, ["order"] = i } });
            ops.Add(new Include { Parent = a, Child = o });
            i++;
        }
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);

    /// <summary>Прочитать агентов из метаграфа (со снимка хранилища или из рабочей памяти). Отключённые агенты и
    /// правила пропускаются, как и агенты с испорченным описанием. Агентом считается только элемент с системным kind=agent.</summary>
    public static async Task<List<LoadedAgent>> LoadAgentsAsync(IGraphSnapshot snap, List<string>? errors = null)
    {
        var res = new List<LoadedAgent>();
        IEnumerable<ElementInfo> candidates = snap is Net.WorkingMemory wm
            ? wm.ByKind("agent").Select(wm.Get).OfType<ElementInfo>().Where(e => e.Active).ToList()
            : await snap.FindByAttrAsync("kind", Value.Str("agent"));
        foreach (var a in candidates.Where(e => e.SystemAttrs.Contains("kind") && e.Get("kind")?.Text == "agent").OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            if (a.Get("enabled") is { Text: "false" }) continue;
            try
            {
                var def = RuleParser.ParseAgent(a.Get("def")?.Text ?? throw new RuleException("у агента нет def"));
                var rules = new List<LoadedRule>();
                var children = await snap.GetElementsAsync(await snap.GetChildrenAsync(a.Id));
                foreach (var r in children.Where(c => c.SystemAttrs.Contains("kind") && c.Get("kind")?.Text == "rule" && c.Active)
                             .OrderBy(c => (long?)c.Get("order")?.ToObject() ?? 0))
                {
                    if (r.Get("enabled") is { Text: "false" }) continue;
                    rules.Add(new LoadedRule(r.Id, RuleParser.ParseRule(r.Get("def")?.Text ?? throw new RuleException("у правила нет def")),
                        (int)((long?)r.Get("order")?.ToObject() ?? 0)));
                }
                var scope = new List<string>();
                foreach (var e in (await snap.GetEdgesOfAsync(a.Id)).Where(e => e.SourceId == a.Id))
                    if (await snap.GetElementAsync(e.EdgeId) is { Active: true } edge && edge.SystemAttrs.Contains("kind") && edge.Get("kind")?.Text == "scope")
                        scope.Add(e.TargetId);
                if (def.ScopeRoots.Count > 0 && scope.Count == 0)
                {
                    // область была задана, но все рёбра scope отключены: агент не должен молча начать видеть весь граф
                    errors?.Add($"агент {a.Id}: область задана, но активных рёбер kind=scope нет — агент не работает");
                    continue;
                }
                res.Add(new LoadedAgent(a.Id, def, rules, scope.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList()));
            }
            catch (Exception e) when (e is RuleException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
                // описание испорчено прямой записью атрибута: агент не загружается, остальные работают
                errors?.Add($"агент {a.Id}: {e.Message}");
            }
        }
        return res;
    }
}
