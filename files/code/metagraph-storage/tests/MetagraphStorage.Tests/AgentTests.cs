using Dapper;
using MetagraphAgents;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

[Collection("pg")]
public sealed class AgentTests(PostgresFixture pg) : IAsyncLifetime
{
    private AgentEnv E = null!;
    public async Task InitializeAsync() => E = await AgentEnv.StartAsync(pg);
    public async Task DisposeAsync() => await E.DisposeAsync();

    private async Task<(string s, string g)> StudentInGroup(string name, int course, string group)
    {
        var g = await E.Group(group);
        var s = await E.Student(name, course);
        await E.Edge(s, g, "учится в");
        return (s, g);
    }

    [Fact]
    public async Task Agent_is_stored_as_metagraph_fragment()
    {
        var agentId = await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        var snap = await E.Reader.SnapshotAsync();
        var agent = (await snap.GetElementAsync(agentId))!;
        Assert.Equal("agent", agent.Get("kind")!.Text);
        Assert.Contains("kind", agent.SystemAttrs);
        var rule = (await snap.GetElementsAsync(await snap.GetChildrenAsync(agentId))).Single();
        Assert.Equal("rule", rule.Get("kind")!.Text);
        // правило связано рёбрами с антецедентом (e2) и консеквентом (e3)
        var edges = await snap.GetEdgesOfAsync(rule.Id);
        var kinds = new List<string>();
        foreach (var e in edges) kinds.Add((await snap.GetElementAsync(e.EdgeId))!.Get("kind")!.Text!);
        Assert.Equal(["antecedent", "consequent"], kinds.Order());
        var pattern = await snap.GetElementAsync(edges.First(e => e.SourceId == rule.Id && kinds[edges.ToList().IndexOf(e)] == "antecedent").TargetId);
        var inner = await snap.GetElementsAsync(await snap.GetChildrenAsync(pattern!.Id));
        Assert.Equal(["pattern_link", "pattern_node", "pattern_node", "pattern_not"], inner.Select(i => i.Get("kind")!.Text!).Order());
        // и читается обратно
        var loaded = Assert.Single(await AgentCatalog.LoadAgentsAsync(snap));
        Assert.Equal("Карточка студента", loaded.Rules.Single().Def.Name);
    }

    [Fact]
    public async Task Rule_creates_card_with_copied_data_and_fires_once()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var (s, g) = await StudentInGroup("Иван", 2, "ИУ5-61");
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());

        var card = Assert.Single(await E.ActiveOfType("Карточка"));
        Assert.Equal(Value.Str("Иван"), card.Get("name"));
        Assert.Equal(Value.Str("ИУ5-61"), card.Get("group"));
        var snap = await E.Reader.SnapshotAsync();
        var linked = (await snap.GetEdgesOfAsync(card.Id)).Select(e => e.TargetId).Order().ToList();
        Assert.Equal(new[] { s, g }.Order(), linked);

        // рефракция + not: повторный прогон ничего не делает
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Карточка"));

        // происхождение: автор — агент, есть причина и глубина каскада
        await using var c = await pg.DataSource.OpenConnectionAsync();
        var row = await c.QuerySingleAsync<(string author_kind, string author_id, Guid? cause_id, int cascade_depth)>(
            "SELECT author_kind, author_id, cause_id, cascade_depth FROM outbox WHERE event_type = 'ChangeSetCommitted' ORDER BY seq DESC LIMIT 1");
        Assert.Equal(("agent", "Карточки"), (row.author_kind, row.author_id));
        Assert.NotNull(row.cause_id);
        Assert.Equal(1, row.cascade_depth);
        var run = Assert.Single(await E.Engine.State.LoadRunsAsync());
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Rule_reacts_to_attribute_change_and_ignores_students_who_do_not_match()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var (s, _) = await StudentInGroup("Петр", 1, "Г1");
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        Assert.Empty(await E.ActiveOfType("Карточка"));
        await E.Commit(new SetAttr { Element = s, Name = "course", Value = 2 });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Карточка"));
    }

    [Fact]
    public async Task Rule_added_while_running_runs_over_existing_data()
    {
        await E.Engine.InitializeAsync();
        await StudentInGroup("А", 3, "Г");
        await StudentInGroup("Б", 2, "Г2");
        await E.Engine.RunToQuiescenceAsync();
        Assert.Empty(await E.ActiveOfType("Карточка"));
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent); // добавлено во время работы
        Assert.Equal(2, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(2, (await E.ActiveOfType("Карточка")).Count);
    }

    [Fact]
    public async Task Negation_blocks_and_unblocks()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        await StudentInGroup("Иван", 2, "Г");
        await E.Engine.RunToQuiescenceAsync();
        var card = Assert.Single(await E.ActiveOfType("Карточка"));
        // карточку отключили: блокирующего элемента больше нет, совпадение появилось снова и срабатывает снова
        await E.Commit(new Disable { Element = card.Id });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        var cards = await E.ActiveOfType("Карточка");
        Assert.Single(cards);
        Assert.NotEqual(card.Id, cards[0].Id);
    }

    [Fact]
    public async Task Refraction_survives_restart()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        await StudentInGroup("Иван", 2, "Г");
        await E.Engine.RunToQuiescenceAsync();

        var restarted = E.NewEngine();
        await restarted.InitializeAsync();
        Assert.Equal(0, await restarted.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Карточка"));
        await StudentInGroup("Мария", 4, "Г3");
        Assert.Equal(1, await restarted.RunToQuiescenceAsync());
        Assert.Equal(2, (await E.ActiveOfType("Карточка")).Count);
    }

    [Fact]
    public async Task Activation_not_executed_before_stop_is_executed_after_restart()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        await StudentInGroup("Иван", 2, "Г");
        await E.Engine.ProcessEventsAsync();           // активация в повестке (pending), но не исполнена
        Assert.Equal(1, E.Engine.Agenda.PendingCount);
        var restarted = E.NewEngine();
        await restarted.InitializeAsync();
        Assert.Equal(1, await restarted.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Карточка"));
    }

    [Fact]
    public async Task Cascade_depth_limit_stops_a_runaway_rule()
    {
        const string runaway = """
        { "name": "Размножение", "rules": [ { "name": "Каждый студент порождает студента",
          "pattern": { "nodes": [ { "var": "?s", "type_name": "Student" } ] },
          "ops": [ { "op": "create_element", "type_name": "Student", "attrs": { "name": "копия" } } ] } ] }
        """;
        await E.DisposeAsync();
        var e = await AgentEnv.StartAsync(pg, new RuleEngineOptions { MaxCascadeDepth = 5 });
        E = e;
        await AgentCatalog.CreateAgentAsync(e.Writer, runaway);
        await e.Engine.InitializeAsync();
        await e.Student("исходный", 1);
        await e.Engine.RunToQuiescenceAsync();
        var runs = await e.Engine.State.LoadRunsAsync();
        Assert.Contains(runs, r => r.Status == RunStatus.Failed && r.Error!.Contains("cascade_depth"));
        Assert.Equal(6, (await e.ActiveOfType("Student")).Count); // исходный + 5 копий
        Assert.Equal(5, runs.Count(r => r.Status == RunStatus.Succeeded));
    }

    [Fact]
    public async Task Changed_data_between_trigger_and_write_is_detected_by_preconditions_and_retried()
    {
        const string copier = """
        { "name": "Копия имени", "rules": [ { "name": "Копировать имя",
          "pattern": { "nodes": [ { "var": "?s", "type_name": "Student" } ] },
          "ops": [ { "op": "create_element", "type_name": "Copy", "attrs": { "name": "?s.name" } } ] } ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, copier);
        await E.Engine.InitializeAsync();
        var s = await E.Student("Старое", 1);
        await E.Engine.ProcessEventsAsync();
        var ready = E.Engine.TakeReady();
        await E.Commit(new SetAttr { Element = s, Name = "name", Value = "Новое" }); // данные изменились до записи
        foreach (var a in ready) await E.Engine.Executor.ExecuteAsync(a);
        await E.Engine.RunToQuiescenceAsync();
        var runs = await E.Engine.State.LoadRunsAsync();
        Assert.Equal([RunStatus.Rejected, RunStatus.Succeeded], runs.Select(r => r.Status));
        Assert.Equal(Value.Str("Новое"), Assert.Single(await E.ActiveOfType("Copy")).Get("name"));
    }

    [Fact]
    public async Task Agents_cannot_change_system_elements_directly()
    {
        const string bad = """
        { "name": "Злой", "system": true, "rules": [ { "name": "Трогать агентов",
          "pattern": { "nodes": [ { "var": "?x", "where": [["kind", "=", "agent"]] } ] },
          "ops": [ { "op": "set_attr", "element": "?x", "name": "note", "value": 1 } ] } ] }
        """;
        await E.Engine.InitializeAsync();
        await AgentCatalog.CreateAgentAsync(E.Writer, bad);
        await E.Engine.RunToQuiescenceAsync();
        var run = Assert.Single(await E.Engine.State.LoadRunsAsync());
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("proposal", run.Error);
    }

    [Fact]
    public async Task Disabled_rule_is_removed_from_the_network()
    {
        var agentId = await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        Assert.Single(E.Engine.Network.Rules);
        await E.Commit(new SetAttr { Element = agentId, Name = "enabled", Value = false, System = true });
        await E.Engine.RunToQuiescenceAsync();
        Assert.Empty(E.Engine.Network.Rules);
        await StudentInGroup("Иван", 2, "Г");
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
    }

    [Fact]
    public async Task Priority_salience_orders_the_agenda()
    {
        const string two = """
        { "name": "Приоритеты", "rules": [
          { "name": "низкий", "salience": 1, "pattern": { "nodes": [ { "var": "?s", "type_name": "Student" } ] },
            "ops": [ { "op": "create_element", "type_name": "Mark", "attrs": { "name": "low" } } ] },
          { "name": "высокий", "salience": 10, "pattern": { "nodes": [ { "var": "?s", "type_name": "Student" } ] },
            "ops": [ { "op": "create_element", "type_name": "Mark", "attrs": { "name": "high" } } ] } ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, two);
        await E.Engine.InitializeAsync();
        await E.Student("x", 1);
        await E.Engine.ProcessEventsAsync();
        Assert.Equal(["высокий", "низкий"], E.Engine.TakeReady().Select(a => a.Rule.Def.Name));
    }
}

[Collection("pg")]
public sealed class NetworkEdgeCaseTests(PostgresFixture pg)
{
    private const string EdgeRule = """
    { "name": "Ребро", "rules": [ { "name": "A-B",
      "pattern": { "nodes": [ { "var": "?a", "type_name": "A" }, { "var": "?b", "type_name": "B" } ],
                   "links": [ { "kind": "edge", "from": "?a", "to": "?b" } ] },
      "ops": [ { "op": "set_attr", "element": "?a", "name": "seen", "value": 1 } ] } ] }
    """;

    [Fact]
    public async Task Match_survives_when_one_of_two_parallel_edges_is_disabled()
    {
        await using var e = await AgentEnv.StartAsync(pg);
        await AgentCatalog.CreateAgentAsync(e.Writer, EdgeRule);
        await e.Engine.InitializeAsync();
        var a = await e.Create("A", new());
        var b = await e.Create("B", new());
        var e1 = await e.Edge(a, b);
        var e2 = await e.Edge(a, b);
        await e.Engine.ProcessEventsAsync();
        Assert.Single(e.Engine.Network.AllActive());
        foreach (var victim in new[] { e1, e2 })
        {
            await e.Commit(new Disable { Element = victim });
            await e.Engine.ProcessEventsAsync();
            var expected = (await e.Engine.ReferenceMatchesAsync()).Values.Sum(v => v.Count);
            Assert.Equal(expected, e.Engine.Network.AllActive().Count());
            if (victim == e1) Assert.Equal(1, expected);   // осталось параллельное ребро
            else Assert.Equal(0, expected);
        }
    }

    [Fact]
    public async Task Rete_only_recomputes_rules_the_change_can_touch()
    {
        // 300 правил, у каждого свой тип: изменение одного элемента затрагивает ровно одно правило
        var rules = string.Join(",", Enumerable.Range(0, 300).Select(i => $$"""
          { "name": "T{{i}}", "pattern": { "nodes": [ { "var": "?x", "type_name": "T{{i}}", "where": [["v", ">", 0]] } ] },
            "ops": [ { "op": "set_attr", "element": "?x", "name": "seen", "value": 1 } ] }
        """));
        await using var e = await AgentEnv.StartAsync(pg);
        await AgentCatalog.CreateAgentAsync(e.Writer, $$"""{ "name": "Много", "rules": [ {{rules}} ] }""");
        await e.Engine.InitializeAsync();
        Assert.Equal(300, e.Engine.Network.Rules.Count);
        var before = e.Engine.Network.Metrics.AffectedRules;
        await e.Create("T42", new() { ["v"] = 1 });
        await e.Engine.ProcessEventsAsync();
        var affected = e.Engine.Network.Metrics.AffectedRules - before;
        Assert.Equal(1, affected);                                   // перебором было бы 300
        Assert.Single(e.Engine.Network.AllActive());
    }

    [Fact]
    public async Task Alpha_nodes_are_shared_between_rules_with_the_same_checks()
    {
        var alpha = new MetagraphAgents.Net.AlphaNetwork();
        var spec1 = new AlphaSpec(AlphaView.Default, "vertex", "Student", [new Cond("course", ">=", Value.Int(2))]);
        var spec2 = new AlphaSpec(AlphaView.Default, "vertex", "Student", [new Cond("course", ">=", Value.Int(2)), new Cond("name", "exists", null)]);
        var m1 = alpha.Register(spec1);
        var nodes = alpha.NodeCount;
        Assert.Same(m1, alpha.Register(spec1));                       // та же проверка — та же память
        Assert.Equal(nodes, alpha.NodeCount);
        alpha.Register(spec2);                                        // более частная проверка достраивает ветку
        Assert.Equal(nodes + 2, alpha.NodeCount);
        await Task.CompletedTask;
    }
}
