using System.Diagnostics;
using MetagraphAgents;
using MetagraphStorage;
using Xunit.Abstractions;

namespace MetagraphStorage.Tests;

/// <summary>
/// Сценарии архитектурной проверки, превращённые в регрессионные тесты. До исправления среда исполняла всю повестку
/// разом и давала здесь две карточки, два конфликта и стипендию отчисленному.
/// </summary>
[Collection("pg")]
public sealed class RegressionTests(PostgresFixture pg, ITestOutputHelper output) : IAsyncLifetime
{
    private AgentEnv E = null!;
    public async Task InitializeAsync() => E = await AgentEnv.StartAsync(pg);
    public async Task DisposeAsync() => await E.DisposeAsync();

    private async Task AssertNetworkEqualsReferenceAsync()
    {
        var expected = await E.Engine.ReferenceMatchesAsync();
        foreach (var (id, rule) in E.Engine.Network.Rules)
            Assert.True(E.Engine.Network.ActiveMatches(id).Keys.ToHashSet().SetEquals(expected[id]), $"правило '{rule.Def.Name}': сеть и эталон разошлись");
    }

    [Fact]
    public async Task Not_guard_holds_when_one_changeset_gives_two_matches()
    {
        // студент сразу в двух группах: два совпадения, но not {карточка у ?s} разрешает только одну карточку
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var s = await E.Student("Иван", 3);
        var g1 = await E.Group("Г1");
        var g2 = await E.Group("Г2");
        await E.Commit(
            new CreateEdge { Source = s, Target = g1, Attrs = { ["label"] = "учится в" } },
            new CreateEdge { Source = s, Target = g2, Attrs = { ["label"] = "учится в" } });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Карточка"));
        Assert.Equal([RunStatus.Succeeded], (await E.Engine.State.LoadRunsAsync()).Select(r => r.Status));
        await AssertNetworkEqualsReferenceAsync();
    }

    [Fact]
    public async Task Symmetric_matches_of_the_conflict_demo_give_one_conflict()
    {
        // демо-агент 12.10: пара назначений (A,B) и (B,A) — это одно противоречие
        const string agent = """
        { "name": "Противоречия", "rules": [ {
          "name": "Пересечение назначений",
          "pattern": {
            "distinct": true,
            "nodes": [ { "var": "?p", "type_name": "Person" }, { "var": "?a", "type_name": "Назначение" }, { "var": "?b", "type_name": "Назначение" } ],
            "links": [ { "kind": "edge", "from": "?a", "to": "?p" }, { "kind": "edge", "from": "?b", "to": "?p" } ],
            "join": [ ["?a.from", "<=", "?b.to"], ["?b.from", "<=", "?a.to"] ],
            "not": [ { "nodes": [ { "var": "?k", "type_name": "Конфликт" } ],
                       "links": [ { "kind": "edge", "from": "?k", "to": "?a" }, { "kind": "edge", "from": "?k", "to": "?b" } ] } ]
          },
          "ops": [
            { "op": "create_element", "type_name": "Конфликт", "as": "?c", "attrs": { "who": "?p.name" } },
            { "op": "create_edge", "from": "?c", "to": "?a" },
            { "op": "create_edge", "from": "?c", "to": "?b" }
          ] } ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, agent);
        await E.Engine.InitializeAsync();
        var p = await E.Create("Person", new() { ["name"] = "Иванов" });
        var a = await E.Create("Назначение", new() { ["from"] = 1, ["to"] = 10 });
        var b = await E.Create("Назначение", new() { ["from"] = 5, ["to"] = 15 });
        await E.Edge(a, p);
        await E.Edge(b, p);
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Single(await E.ActiveOfType("Конфликт"));
        await AssertNetworkEqualsReferenceAsync();

        // третье назначение пересекается с обоими: ещё два противоречия, по одному на пару
        var c = await E.Create("Назначение", new() { ["from"] = 8, ["to"] = 9 });
        await E.Edge(c, p);
        Assert.Equal(2, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(3, (await E.ActiveOfType("Конфликт")).Count);
        await AssertNetworkEqualsReferenceAsync();
    }

    [Fact]
    public async Task Salience_lets_the_stronger_rule_cancel_the_weaker_one()
    {
        const string agent = """
        { "name": "Приоритеты", "rules": [
          { "name": "Стипендия", "salience": 0,
            "pattern": { "nodes": [ { "var": "?s", "type_name": "Student", "where": [["grade", ">=", 5], ["status", "missing"]] } ] },
            "ops": [ { "op": "create_element", "type_name": "Стипендия", "attrs": { "to": "?s.name" } } ] },
          { "name": "Отчислить", "salience": 10,
            "pattern": { "nodes": [ { "var": "?s", "type_name": "Student", "where": [["debt", ">", 3], ["status", "missing"]] } ] },
            "ops": [ { "op": "set_attr", "element": "?s", "name": "status", "value": "отчислен" } ] }
        ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, agent);
        await E.Engine.InitializeAsync();
        await E.Create("Student", new() { ["name"] = "Иван", ["debt"] = 5, ["grade"] = 5 });
        await E.Create("Student", new() { ["name"] = "Мария", ["debt"] = 0, ["grade"] = 5 });
        Assert.Equal(2, await E.Engine.RunToQuiescenceAsync());
        var grant = Assert.Single(await E.ActiveOfType("Стипендия"));      // только Марии: Иван отчислен раньше
        Assert.Equal(Value.Str("Мария"), grant.Get("to"));
        Assert.All(await E.Engine.State.LoadRunsAsync(), r => Assert.Equal(RunStatus.Succeeded, r.Status));
    }

    [Fact]
    public async Task Untyped_pattern_does_not_match_agents_rules_or_the_alpha_network()
    {
        const string agent = """
        { "name": "Метки", "rules": [ {
          "name": "Пометить всё",
          "pattern": { "nodes": [ { "var": "?x", "where": [["seen", "missing"]] } ] },
          "ops": [ { "op": "set_attr", "element": "?x", "name": "seen", "value": true } ] } ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, agent);
        await E.Engine.InitializeAsync();
        var s = await E.Student("Иван", 2);
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());            // только пользовательский элемент
        var run = Assert.Single(await E.Engine.State.LoadRunsAsync());
        Assert.Equal(RunStatus.Succeeded, run.Status);
        var all = await (await E.Reader.SnapshotAsync()).ListElementsAsync();
        Assert.Equal([s], all.Where(e => e.Get("seen") is not null).Select(e => e.Id));
        Assert.Contains(all, e => e.Get("kind")?.Text == "alpha_node");    // системные элементы в графе есть, но правило их не видит
    }

    [Fact]
    public async Task Refraction_is_keyed_by_bound_elements_so_a_rename_does_not_refire()
    {
        // Осознанное решение: рефракция по набору связанных элементов. Смена атрибута, который не входит в условия,
        // совпадение не меняет и правило повторно не запускает; производные данные обновляет отдельное правило.
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var s = await E.Student("Иван", 2);
        var g = await E.Group("Г1");
        await E.Edge(s, g, "учится в");
        await E.Engine.RunToQuiescenceAsync();
        await E.Commit(new SetAttr { Element = s, Name = "name", Value = "Пётр" });
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(Value.Str("Иван"), (await E.ActiveOfType("Карточка")).Single().Get("name"));
    }

    [Fact]
    public async Task A_changeset_with_more_events_than_the_read_limit_is_processed_whole()
    {
        const string agent = """
        { "name": "Большие", "rules": [ { "name": "Большой элемент",
          "pattern": { "nodes": [ { "var": "?x", "type_name": "Big", "where": [["a24", "exists"]] } ] },
          "ops": [ { "op": "set_attr", "element": "?x", "name": "seen", "value": true } ] } ] }
        """;
        await AgentCatalog.CreateAgentAsync(E.Writer, agent);
        await E.Engine.InitializeAsync();
        // 450 элементов по 25 атрибутов: больше 10 000 событий в одном ChangeSet
        var ops = Enumerable.Range(0, 450).Select(i =>
        {
            var el = new CreateElement { SystemAttrs = { ["type_name"] = "Big" } };
            for (var k = 0; k < 25; k++) el.Attrs[$"a{k}"] = k;
            return (Operation)el;
        }).ToArray();
        await E.Commit(ops);
        await E.Engine.ProcessEventsAsync();
        Assert.Equal(450, E.Engine.Network.AllActive().Count());
    }

    // Масштаб: N студентов в одной группе (вершина-хаб), правило «Карточка» с not. Работа на одного студента постоянна.
    [Theory]
    [InlineData(100)]
    [InlineData(400)]
    [InlineData(2000)]
    public async Task Card_rule_scales_linearly_with_a_hub_vertex(int n)
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, AgentEnv.CardAgent);
        await E.Engine.InitializeAsync();
        var g = await E.Group("Г");
        for (var i = 0; i < n; i += 100)
            await E.Commit(Enumerable.Range(i, Math.Min(100, n - i)).SelectMany(j => new Operation[]
            {
                new CreateElement { Alias = $"$s{j}", Attrs = { ["name"] = $"С{j}", ["course"] = 2 }, SystemAttrs = { ["type_name"] = "Student" } },
                new CreateEdge { Source = $"$s{j}", Target = g, Attrs = { ["label"] = "учится в" } },
            }).ToArray());
        var sw = Stopwatch.StartNew();
        var fired = await E.Engine.RunToQuiescenceAsync();
        sw.Stop();
        var m = E.Engine.Network.Metrics;
        output.WriteLine($"N={n}: исполнено={fired}, время={sw.Elapsed.TotalSeconds:F1} с, на активацию={sw.Elapsed.TotalMilliseconds / Math.Max(1, fired):F2} мс, " +
                         $"шагов соединения={m.JoinChecks} ({(double)m.JoinChecks / n:F1} на студента), проверок not={m.NotChecks}, пакетов={m.Batches}");
        Assert.Equal(n, fired);
        Assert.Equal(n, (await E.ActiveOfType("Карточка")).Count);
        Assert.True(m.JoinChecks <= 40L * n, $"работа сети растёт быстрее линейной: {m.JoinChecks} шагов на {n} студентов");
        Assert.True(m.NotChecks <= 4L * n, $"not перепроверяется слишком часто: {m.NotChecks} на {n} студентов");
    }

    // Добавление агента с K правилами во время работы при M элементах в базе.
    [Theory]
    [InlineData(200, 1000)]
    public async Task Rules_added_at_runtime_cost_one_pass_over_working_memory(int rules, int elements)
    {
        await E.DisposeAsync();
        E = await AgentEnv.StartAsync(pg, new RuleEngineOptions { ProjectAlphaNetwork = false });   // меряем сеть, а не запись проекции
        await E.Engine.InitializeAsync();
        for (var i = 0; i < elements; i += 250)
            await E.Commit(Enumerable.Range(i, 250).Select(j => (Operation)new CreateElement
            { Attrs = { ["name"] = $"E{j}", ["a"] = j % rules }, SystemAttrs = { ["type_name"] = $"T{j % rules}" } }).ToArray());
        await E.Engine.RunToQuiescenceAsync();
        var rs = string.Join(",", Enumerable.Range(0, rules).Select(i => $$"""
          { "name": "r{{i}}", "pattern": { "nodes": [ { "var": "?x", "type_name": "T{{i}}", "where": [["a", "=", {{i}}]] } ] },
            "ops": [ { "op": "set_attr", "element": "?x", "name": "seen", "value": true } ] }
        """));
        await AgentCatalog.CreateAgentAsync(E.Writer, $$"""{ "name": "Много", "rules": [ {{rs}} ] }""");
        var sw = Stopwatch.StartNew();
        await E.Engine.ProcessEventsAsync();
        sw.Stop();
        output.WriteLine($"правил={rules}, элементов={elements}: подхват агента на ходу занял {sw.Elapsed.TotalMilliseconds:F0} мс ({sw.Elapsed.TotalMilliseconds / rules:F1} мс на правило)");
        Assert.Equal(rules, E.Engine.Network.Rules.Count);
        Assert.Equal(elements, E.Engine.Network.AllActive().Count());
    }
}
