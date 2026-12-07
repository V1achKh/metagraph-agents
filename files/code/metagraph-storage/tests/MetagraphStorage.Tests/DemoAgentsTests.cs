using System.Diagnostics;
using MetagraphAgents;
using MetagraphAgents.Demo;
using MetagraphStorage;
using Xunit.Abstractions;

namespace MetagraphStorage.Tests;

/// <summary>
/// Демонстрационные агенты раздела 12.10 (и списка «Укрупнённой архитектуры платформы v1»): проверка заполненности,
/// обнаружение противоречия, формирование уведомления, вывод нового элемента, каскад, замер на 1000 правилах.
/// Описания агентов — те же файлы examples/agents/*.json, что использует демо-программа.
/// </summary>
[Collection("pg")]
public sealed class DemoAgentsTests(PostgresFixture pg, ITestOutputHelper output) : IAsyncLifetime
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

    private async Task<string> Student(string name, string? container, string? email = null, string? phone = null, int course = 2)
    {
        var attrs = new Dictionary<string, Value> { ["name"] = name, ["course"] = course };
        if (email is not null) attrs["email"] = email;
        if (phone is not null) attrs["телефон"] = phone;
        var s = await E.Create("Student", attrs);
        if (container is not null) await E.Commit(new Include { Parent = container, Child = s });
        return s;
    }

    private static DateTimeOffset D(string date) => DateTimeOffset.Parse(date + "T00:00:00Z");

    private async Task<string> Assignment(string teacher, string name, string from, string to)
    {
        var a = await E.Create("Назначение", new() { ["name"] = name, ["действует_с"] = D(from), ["действует_по"] = D(to) });
        await E.Commit(new CreateEdge { Source = a, Target = teacher, Attrs = { ["label"] = "назначение" } });
        return a;
    }

    // ------------------------------------------------------------------ проверка заполненности

    [Fact]
    public async Task Completeness_agent_files_and_withdraws_remarks_within_its_scope()
    {
        var faculty = await E.Create("Факультет", new() { ["name"] = "ИУ" });
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Completeness, [faculty]));
        await E.Engine.InitializeAsync();
        var ivan = await Student("Иван", faculty, email: "ivan@bmstu.ru");                 // нет телефона
        await Student("Анна", faculty);                                                    // нет ничего
        await Student("Олег", faculty, email: "oleg@bmstu.ru", phone: "+7 900 000-00-01"); // всё заполнено
        await Student("Сергей", null);                                                     // вне области агента
        Assert.Equal(3, await E.Engine.RunToQuiescenceAsync());
        var remarks = await E.ActiveOfType("Замечание");
        Assert.Equal(["Анна/email", "Анна/телефон", "Иван/телефон"],
            remarks.Select(r => $"{r.Get("студент")!.Text}/{r.Get("поле")!.Text}").Order(StringComparer.Ordinal));

        // Иван заполнил телефон — замечание снято; стёр email — появилось новое замечание
        await E.Commit(new SetAttr { Element = ivan, Name = "телефон", Value = "+7 900 000-00-02" });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.DoesNotContain(await E.ActiveOfType("Замечание"), r => r.Get("студент")!.Text == "Иван");
        await E.Commit(new SetAttr { Element = ivan, Name = "email", Value = Value.Null });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Contains(await E.ActiveOfType("Замечание"), r => r.Get("студент")!.Text == "Иван" && r.Get("поле")!.Text == "email");

        // замечания лежат в области агента, повторных срабатываний нет
        var snap = await E.Reader.SnapshotAsync();
        var inFaculty = (await snap.GetChildrenAsync(faculty)).ToHashSet();
        Assert.All(await E.ActiveOfType("Замечание"), r => Assert.Contains(r.Id, inFaculty));
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());
        await AssertNetworkEqualsReferenceAsync();
    }

    // ------------------------------------------------------------------ обнаружение противоречия

    [Fact]
    public async Task Conflict_agent_finds_each_overlapping_pair_once()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Conflicts));
        await E.Engine.InitializeAsync();
        var petrov = await E.Create("Преподаватель", new() { ["name"] = "Петров" });
        var sidorova = await E.Create("Преподаватель", new() { ["name"] = "Сидорова" });
        await Assignment(petrov, "лекции ИУ5-31Б", "2026-09-01", "2026-12-31");
        await Assignment(petrov, "лекции ИУ6-31Б", "2026-11-01", "2027-01-31");
        await Assignment(sidorova, "семинары, осень", "2026-09-01", "2026-10-31");
        await Assignment(sidorova, "семинары, зима", "2026-11-01", "2026-12-31");   // не пересекается с осенними
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        var conflict = Assert.Single(await E.ActiveOfType("Конфликт"));
        Assert.Equal(Value.Str("Петров"), conflict.Get("преподаватель"));

        // третье назначение пересекается с обоими: ещё два противоречия, по одному на пару
        await Assignment(petrov, "консультации", "2026-12-01", "2026-12-15");
        Assert.Equal(2, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(3, (await E.ActiveOfType("Конфликт")).Count);

        // назначение у Сидоровой сдвинули так, что периоды пересеклись
        var autumn = (await E.ActiveOfType("Назначение")).Single(a => a.Get("name")!.Text == "семинары, осень");
        await E.Commit(new SetAttr { Element = autumn.Id, Name = "действует_по", Value = D("2026-11-15") });
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(4, (await E.ActiveOfType("Конфликт")).Count);
        await AssertNetworkEqualsReferenceAsync();
    }

    // ------------------------------------------------------------------ формирование уведомления

    [Fact]
    public async Task Notification_agent_reacts_to_results_of_other_agents()
    {
        var faculty = await E.Create("Факультет", new() { ["name"] = "ИУ" });
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Completeness, [faculty]));
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Conflicts));
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Notifications));
        await E.Engine.InitializeAsync();
        await Student("Анна", faculty, email: "anna@bmstu.ru");
        var petrov = await E.Create("Преподаватель", new() { ["name"] = "Петров" });
        await Assignment(petrov, "лекции", "2026-09-01", "2026-12-31");
        await Assignment(petrov, "практика", "2026-12-01", "2027-01-31");
        Assert.Equal(4, await E.Engine.RunToQuiescenceAsync());           // замечание, конфликт и по уведомлению на каждый

        var notes = await E.ActiveOfType("Уведомление");
        Assert.Equal(["Неполные данные → Анна", "Пересечение назначений → Петров"],
            notes.Select(n => $"{n.Get("тема")!.Text} → {n.Get("кому")!.Text}").Order());
        Assert.All(notes, n => Assert.Equal(Value.Str("новое"), n.Get("статус")));

        // уведомление — следующее звено цепочки: глубина каскада 2, причина — ChangeSet первого агента
        var runs = await E.Engine.State.LoadRunsAsync();
        Assert.All(runs, r => Assert.Equal(RunStatus.Succeeded, r.Status));
        Assert.Equal([1, 1, 2, 2], runs.Select(r => r.CascadeDepth).Order());
        await AssertNetworkEqualsReferenceAsync();
    }

    // ------------------------------------------------------------------ вывод нового элемента с областью агента

    [Fact]
    public async Task Card_agents_with_different_scopes_work_on_their_own_departments()
    {
        var iu5 = await E.Create("Кафедра", new() { ["name"] = "ИУ5" });
        var iu6 = await E.Create("Кафедра", new() { ["name"] = "ИУ6" });
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Cards, [iu5]));
        await E.Engine.InitializeAsync();
        foreach (var (dept, group, students) in new[] { (iu5, "ИУ5-31Б", new[] { "Иван", "Мария" }), (iu6, "ИУ6-31Б", new[] { "Анна" }) })
        {
            var g = await E.Group(group);
            await E.Commit(new Include { Parent = dept, Child = g });
            foreach (var name in students)
            {
                var s = await Student(name, dept);
                await E.Edge(s, g, "учится в");
            }
        }
        Assert.Equal(2, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(["Иван", "Мария"], (await E.ActiveOfType("Карточка")).Select(c => c.Get("name")!.Text!).Order());

        // второй экземпляр того же агента с областью ИУ6 — карточка появляется и у Анны
        var json = DemoAgents.Json(DemoAgents.Cards, [iu6]).Replace("\"Карточки\"", "\"Карточки ИУ6\"");
        await AgentCatalog.CreateAgentAsync(E.Writer, json);
        Assert.Equal(1, await E.Engine.RunToQuiescenceAsync());
        Assert.Equal(3, (await E.ActiveOfType("Карточка")).Count);
        await AssertNetworkEqualsReferenceAsync();
    }

    // ------------------------------------------------------------------ каскад

    [Fact]
    public async Task Closed_rules_that_would_loop_forever_are_stopped_by_the_cascade_limit()
    {
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Json(DemoAgents.Cascade));
        await E.Engine.InitializeAsync();
        await E.Create("Лампа", new() { ["состояние"] = "вкл" });
        await E.Engine.RunToQuiescenceAsync();
        var runs = await E.Engine.State.LoadRunsAsync();
        Assert.Equal(E.Engine.Options.MaxCascadeDepth, runs.Count(r => r.Status == RunStatus.Succeeded));
        var stop = Assert.Single(runs, r => r.Status == RunStatus.Failed);
        Assert.Contains("cascade_depth", stop.Error);
        Assert.Equal(0, await E.Engine.RunToQuiescenceAsync());            // остановленная цепочка сама не возобновляется
    }

    // ------------------------------------------------------------------ 1000 правил

    [Fact]
    public async Task Thousand_rules_recompute_only_a_few_per_change()
    {
        await E.DisposeAsync();
        E = await AgentEnv.StartAsync(pg, new RuleEngineOptions { ProjectAlphaNetwork = false });   // меряем сеть, а не запись проекции
        await E.Engine.InitializeAsync();
        await AgentCatalog.CreateAgentAsync(E.Writer, DemoAgents.Generated());
        await E.Engine.ProcessEventsAsync();
        Assert.Equal(1000, E.Engine.Network.Rules.Count);

        var rnd = new Random(7);
        var ids = new List<string>();
        for (var i = 0; i < 1500; i++)
        {
            if (ids.Count < 100 || rnd.Next(3) == 0)
            {
                var attrs = new Dictionary<string, Value> { [$"a{rnd.Next(4)}"] = rnd.Next(50) };
                ids.Add((await E.Commit(new CreateElement { Alias = "$x", Attrs = attrs, SystemAttrs = { ["type_name"] = $"T{rnd.Next(50)}" } })).Created["$x"]);
            }
            else await E.Commit(new SetAttr { Element = ids[rnd.Next(ids.Count)], Name = $"a{rnd.Next(4)}", Value = rnd.Next(50) });
        }
        var m = E.Engine.Network.Metrics;
        var (affected0, batches0) = (m.AffectedRules, m.Batches);
        var sw = Stopwatch.StartNew();
        await E.Engine.ProcessEventsAsync();
        sw.Stop();
        var batches = m.Batches - batches0;
        var avg = (double)(m.AffectedRules - affected0) / batches;
        output.WriteLine($"правил 1000, изменений {batches}: пересчитано в среднем {avg:F2} правила на изменение (перебор проверял бы 1000), " +
                         $"сопоставление {sw.Elapsed.TotalMilliseconds / batches:F2} мс на изменение, активных совпадений {E.Engine.Network.AllActive().Count()}");
        Assert.Equal(1500, batches);
        Assert.InRange(avg, 0.5, 5);
        await AssertNetworkEqualsReferenceAsync();
    }
}
