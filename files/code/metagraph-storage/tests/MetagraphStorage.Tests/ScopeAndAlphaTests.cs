using MetagraphAgents;
using MetagraphAgents.Net;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

/// <summary>Область агента, альфа-сеть фрагментом метаграфа, устойчивость исполнения и фоновая служба.</summary>
[Collection("pg")]
public sealed class ScopeAndAlphaTests(PostgresFixture pg) : IAsyncLifetime
{
    private AgentEnv E = null!;
    public async Task InitializeAsync() => E = await AgentEnv.StartAsync(pg);
    public async Task DisposeAsync() => await E.DisposeAsync();

    private static string ScopedCardAgent(string root) => AgentEnv.CardAgent.Replace("\"name\": \"Карточки\",", $"\"name\": \"Карточки\", \"scope\": [\"{root}\"],");

    private async Task<(string s, string g)> StudentInGroup(string name, string? container)
    {
        var g = await E.Group("Г-" + name);
        var s = await E.Student(name, 2);
        await E.Edge(s, g, "учится в");
        if (container is not null) await E.Commit(new Include { Parent = container, Child = s }, new Include { Parent = container, Child = g });
        return (s, g);
    }

    private async Task AssertNetworkEqualsReferenceAsync()
    {
        var expected = await E.Engine.ReferenceMatchesAsync();
        foreach (var (id, rule) in E.Engine.Network.Rules)
            Assert.True(E.Engine.Network.ActiveMatches(id).Keys.ToHashSet().SetEquals(expected[id]), $"правило '{rule.Def.Name}': сеть и эталон разошлись");
    }

    // ------------------------------------------------------------------ область агента

    [Fact]
    public async Task Scoped_agent_sees_only_its_metavertex_and_keeps_its_results_inside()
    {
        var m1 = await E.Create("Кафедра", new() { ["name"] = "ИУ5" });
        var m2 = await E.Create("Кафедра", new() { ["name"] = "ИУ6" });
        var agentId = await AgentCatalog.CreateAgentAsync(E.Writer, ScopedCardAgent(m1));
        await E.Engine.InitializeAsync();

        // область записана в граф ребром «агент → корень» (e4 лекции)
        var snap = await E.Reader.SnapshotAsync();
        var scopeEdge = Assert.Single(await snap.GetEdgesOfAsync(m1));
        Assert.Equal((agentId, m1), (scopeEdge.SourceId, scopeEdge.TargetId));
        Assert.Equal("scope", (await snap.GetElementAsync(scopeEdge.EdgeId))!.Get("kind")!.Text);

        await StudentInGroup("внутри", m1);
        await StudentInGroup("снаружи", null);
        await StudentInGroup("в чужой", m2);
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        var card = Assert.Single(await E.ActiveOfType("Карточка"));
        Assert.Equal(Value.Str("внутри"), card.Get("name"));

        // результат агента вложен в его область: агент видит свою карточку, not срабатывает, повтора нет
        snap = await E.Reader.SnapshotAsync();
        Assert.Contains(card.Id, await snap.GetChildrenAsync(m1));
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        await AssertNetworkEqualsReferenceAsync();

        // существующий студент попал в область позже — правило срабатывает на нём
        var (late, lateGroup) = await StudentInGroup("позже", null);
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        await E.Commit(new Include { Parent = m1, Child = late }, new Include { Parent = m1, Child = lateGroup });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(2, (await E.ActiveOfType("Карточка")).Count);
        await AssertNetworkEqualsReferenceAsync();

        // карточку студента отключили вручную: блокировки больше нет, правило срабатывает снова, но только в области
        await E.Commit(new Disable { Element = card.Id });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(["внутри", "позже"], (await E.ActiveOfType("Карточка")).Select(c => c.Get("name")!.Text!).Order());
        await AssertNetworkEqualsReferenceAsync();
    }

    [Fact]
    public async Task Scope_follows_nested_containers_and_their_disabling()
    {
        var root = await E.Create("Факультет", new());
        var dept = await E.Create("Кафедра", new());
        await E.Commit(new Include { Parent = root, Child = dept });
        await AgentCatalog.CreateAgentAsync(E.Writer, ScopedCardAgent(root));
        await E.Engine.InitializeAsync();
        await StudentInGroup("вложенный", dept);                // студент внутри кафедры, кафедра внутри факультета
        await E.Engine.ProcessEventsAsync();
        Assert.Single(E.Engine.Network.AllActive());
        await AssertNetworkEqualsReferenceAsync();

        await E.Commit(new Disable { Element = dept });          // контейнер отключён — его содержимое вышло из области
        await E.Engine.ProcessEventsAsync();
        Assert.Empty(E.Engine.Network.AllActive());
        await AssertNetworkEqualsReferenceAsync();

        await E.Commit(new Restore { Element = dept });
        await E.Engine.ProcessEventsAsync();
        Assert.Single(E.Engine.Network.AllActive());
        await AssertNetworkEqualsReferenceAsync();
    }

    [Fact]
    public async Task Agent_whose_scope_edges_are_all_disabled_stops_instead_of_seeing_everything()
    {
        var m1 = await E.Create("Кафедра", new());
        await AgentCatalog.CreateAgentAsync(E.Writer, ScopedCardAgent(m1));
        await E.Engine.InitializeAsync();
        Assert.Single(E.Engine.Network.Rules);
        var scopeEdge = (await (await E.Reader.SnapshotAsync()).GetEdgesOfAsync(m1)).Single();
        await E.Commit(new Disable { Element = scopeEdge.EdgeId });
        await StudentInGroup("кто угодно", null);
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        Assert.Empty(E.Engine.Network.Rules);
        Assert.Contains(E.Engine.Problems, p => p.Contains("область"));
    }

    // ------------------------------------------------------------------ альфа-сеть фрагментом метаграфа

    private async Task<(List<ElementInfo> Roots, List<ElementInfo> Nodes, List<ElementInfo> Memories, List<(ElementInfo Edge, EdgeInfo Ends)> Uses)> AlphaFragmentAsync()
    {
        var snap = await E.Reader.SnapshotAsync();
        var all = (await snap.ListElementsAsync()).Where(e => e.Active).ToList();
        List<ElementInfo> Of(string kind) => all.Where(e => e.SystemAttrs.Contains("kind") && e.Get("kind")!.Text == kind).ToList();
        var uses = new List<(ElementInfo, EdgeInfo)>();
        foreach (var e in Of(AlphaProjector.KindUses)) uses.Add((e, (await snap.GetEdgeAsync(e.Id))!));
        return (Of(AlphaProjector.KindNetwork), Of(AlphaProjector.KindNode), Of(AlphaProjector.KindMemory), uses);
    }

    [Fact]
    public async Task Alpha_network_is_written_as_a_metagraph_fragment_and_shared_between_rules()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var net = E.Engine.Network;
        var f = await AlphaFragmentAsync();
        var root = Assert.Single(f.Roots);
        Assert.Equal(net.Alpha.NodeCount, f.Nodes.Count);
        Assert.Equal(net.Alpha.Memories.Count, f.Memories.Count);
        var rule = net.Rules.Values.Single();
        Assert.Equal(rule.Memories.Count, f.Uses.Count);
        Assert.All(f.Uses, u => Assert.Equal(rule.Id, u.Ends.SourceId));
        Assert.Equal(f.Memories.Select(m => m.Id).Order(), f.Uses.Select(u => u.Ends.TargetId).Order());

        // структура: корень ⊃ узел видимости ⊃ узлы типов ⊃ атрибут ⊃ проверка ⊃ память
        var snap = await E.Reader.SnapshotAsync();
        var view = Assert.Single(await snap.GetElementsAsync(await snap.GetChildrenAsync(root.Id)));
        Assert.Equal("view", view.Get("level")!.Text);
        var types = await snap.GetElementsAsync(await snap.GetChildrenAsync(view.Id));
        Assert.All(types, t => Assert.Equal("type", t.Get("level")!.Text));
        var student = types.Single(t => t.Get("type_name_required")?.Text == "Student");
        var attr = Assert.Single(await snap.GetElementsAsync(await snap.GetChildrenAsync(student.Id)));
        Assert.Equal(("attr", "course"), (attr.Get("level")!.Text, attr.Get("attr")!.Text));
        var test = Assert.Single(await snap.GetElementsAsync(await snap.GetChildrenAsync(attr.Id)));
        Assert.Equal((">=", Value.Int(2)), (test.Get("op")!.Text, test.Get("value")));
        var memory = Assert.Single(await snap.GetElementsAsync(await snap.GetChildrenAsync(test.Id)));
        Assert.Equal(AlphaProjector.KindMemory, memory.Get("kind")!.Text);

        // перезапуск среды ничего не дублирует
        var total = (await snap.ListElementsAsync()).Count;
        var restarted = E.NewEngine();
        await restarted.InitializeAsync();
        await restarted.RunToQuiescenceAsync();
        Assert.Equal(total, (await (await E.Reader.SnapshotAsync()).ListElementsAsync()).Count);

        // второй агент с той же проверкой «Student, course >= 2»: узлы не дублируются, у общей памяти два правила
        const string second = """
        { "name": "Старшие", "rules": [ { "name": "Старший курс",
          "pattern": { "nodes": [ { "var": "?s", "type_name": "Student", "where": [["course", ">=", 2]] } ] },
          "ops": [ { "op": "set_attr", "element": "?s", "name": "senior", "value": true } ] } ] }
        """;
        var secondId = await AgentCatalog.CreateAgentAsync(E.Writer, second);
        await E.Engine.RunToQuiescenceAsync();
        var f2 = await AlphaFragmentAsync();
        Assert.Equal(f.Nodes.Count, f2.Nodes.Count);
        Assert.Equal(f.Memories.Count, f2.Memories.Count);
        Assert.Equal(2, f2.Uses.Count(u => u.Ends.TargetId == memory.Id));

        // агент отключён: его ребро к памяти отключено, общая память осталась
        await E.Commit(new SetAttr { Element = secondId, Name = "enabled", Value = false, System = true });
        await E.Engine.RunToQuiescenceAsync();
        var f3 = await AlphaFragmentAsync();
        Assert.Equal(1, f3.Uses.Count(u => u.Ends.TargetId == memory.Id));
        Assert.Equal(f.Memories.Count, f3.Memories.Count);
        Assert.Empty(E.Engine.Problems);
    }

    [Fact]
    public async Task Alpha_fragment_is_removed_with_the_last_rule_and_restored_when_it_returns()
    {
        var agentId = await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var before = await AlphaFragmentAsync();
        Assert.NotEmpty(before.Nodes);
        await E.Commit(new SetAttr { Element = agentId, Name = "enabled", Value = false, System = true });
        await E.Engine.RunToQuiescenceAsync();
        var off = await AlphaFragmentAsync();
        Assert.Empty(off.Roots); Assert.Empty(off.Nodes); Assert.Empty(off.Memories); Assert.Empty(off.Uses);

        await E.Commit(new SetAttr { Element = agentId, Name = "enabled", Value = true, System = true });
        await E.Engine.RunToQuiescenceAsync();
        var on = await AlphaFragmentAsync();
        Assert.Equal(before.Nodes.Select(n => n.Id).Order(), on.Nodes.Select(n => n.Id).Order());   // те же элементы восстановлены, а не созданы заново
        Assert.Equal(before.Uses.Select(u => u.Edge.Id).Order(), on.Uses.Select(u => u.Edge.Id).Order());
    }

    // ------------------------------------------------------------------ устойчивость исполнения

    private sealed class FlakySink(IChangeSetSink inner, int failures) : IChangeSetSink
    {
        public int Failed;
        public Task<CommitResult> SubmitAsync(ChangeSet cs)
        {
            if (cs.Author.Kind != AuthorKind.Agent || Failed >= failures) return inner.SubmitAsync(cs);
            Failed++;
            throw new WriterUnavailableException("писатель переподключается (тест)");
        }
    }

    [Fact]
    public async Task Writer_outage_defers_the_activation_instead_of_losing_it()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        // писатель недоступен дольше, чем длятся быстрые повторы: 2 попытки по (1 + 1 повтор)
        var sink = new FlakySink(E.Writer, failures: 4);
        var engine = new RuleEngine(pg.DataSource, sink, new RuleEngineOptions
        {
            WriteRetries = 1, RetryDelay = TimeSpan.FromMilliseconds(5), DeferDelay = TimeSpan.FromMilliseconds(30), MaxDeferDelay = TimeSpan.FromMilliseconds(100),
        });
        await engine.InitializeAsync();
        await StudentInGroup("Иван", null);
        Assert.Equal(1, await engine.RunToQuiescenceAsync());
        Assert.Equal(4, sink.Failed);
        Assert.Single(await E.ActiveOfType("Карточка"));
        var runs = await engine.State.LoadRunsAsync();
        Assert.Equal([RunStatus.Deferred, RunStatus.Succeeded], runs.Select(r => r.Status));    // в журнале один отказ, а не каждый повтор
    }

    [Fact]
    public async Task Resync_of_a_running_engine_keeps_pending_activations_and_does_not_refire()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        await StudentInGroup("Иван", null);
        await E.Engine.RunToQuiescenceAsync();
        await StudentInGroup("Мария", null);
        await E.Engine.ProcessEventsAsync();                    // активация Марии в повестке, не исполнена
        await E.Engine.InitializeAsync();                       // пересинхронизация того же экземпляра (так делает AgentHost после сбоя)
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(2, (await E.ActiveOfType("Карточка")).Count);
        await AssertNetworkEqualsReferenceAsync();
    }

    // ------------------------------------------------------------------ фоновая служба

    [Fact]
    public async Task Agent_host_runs_the_cycle_in_the_background()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        using var host = new AgentHost(E.Engine, pg.DataSource) { PollInterval = TimeSpan.FromMilliseconds(200) };
        await host.StartAsync(CancellationToken.None);
        try
        {
            var s = await E.Student("Иван", 3);
            var g1 = await E.Group("Г1");
            var g2 = await E.Group("Г2");
            await E.Commit(
                new CreateEdge { Source = s, Target = g1, Attrs = { ["label"] = "учится в" } },
                new CreateEdge { Source = s, Target = g2, Attrs = { ["label"] = "учится в" } });
            await StudentInGroup("Мария", null);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((await E.ActiveOfType("Карточка")).Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(50);
            await Task.Delay(500);                                   // лишних срабатываний после этого быть не должно
            Assert.Equal(2, (await E.ActiveOfType("Карточка")).Count);
        }
        finally { await host.StopAsync(CancellationToken.None); }
        Assert.All(await E.Engine.State.LoadRunsAsync(), r => Assert.Equal(RunStatus.Succeeded, r.Status));
    }
}
