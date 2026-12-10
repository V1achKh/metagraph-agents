// Демонстрационный сценарий среды агентов (раздел 12.10 архитектуры v2).
//
// Запуск:  MG_CONNECTION="Host=localhost;Username=postgres;Database=mgdemo" dotnet run --project examples/MetagraphStorage.Demo
// База должна быть пустой и в кодировке UTF8. Ключ --no-measure пропускает замер на 1000 правилах.
//
// Что показано:
//   1. агенты создаются из JSON (examples/agents/*.json) и хранятся в метаграфе;
//   2. среда работает фоновой службой и реагирует на события хранилища, а не на вызовы из сценария;
//   3. три агента из «Укрупнённой архитектуры платформы»: проверка заполненности, обнаружение противоречия,
//      формирование уведомления; плюс вывод нового элемента (карточки) и каскад;
//   4. два экземпляра одного агента с разными областями;
//   5. альфа-сеть как фрагмент метаграфа;
//   6. замер: сколько правил пересчитывается на одно изменение при 1000 правил.
using System.Diagnostics;
using MetagraphAgents;
using MetagraphAgents.Demo;
using MetagraphAgents.Net;
using MetagraphStorage;
using Npgsql;

if (args.Contains("--compare-matching"))
{
    MatchingComparison.Run(Console.Out);
    return;
}

if (args.Contains("--compare-beta"))
{
    BetaComparison.Run(Console.Out);
    return;
}

if (args.Contains("--beta-card"))
{
    BetaCardExample.Run(Console.Out);
    return;
}

var cs = Environment.GetEnvironmentVariable("MG_CONNECTION")
         ?? args.FirstOrDefault(a => !a.StartsWith("--"))
         ?? throw new InvalidOperationException("Укажите строку подключения в MG_CONNECTION или первым аргументом");
var measure = !args.Contains("--no-measure");

await using var ds = NpgsqlDataSource.Create(cs);
Console.WriteLine("Применены миграции: " + string.Join(", ", await Migrator.MigrateAsync(ds)));

await using var writer = new StorageWriter(cs);
await writer.StartAsync();
var reader = new MetagraphReader(ds);
var me = Author.User("demo");

async Task<CommitResult> Commit(params Operation[] ops) => await writer.SubmitAsync(new ChangeSet { Author = me, Ops = ops.ToList() });

async Task<string> Create(string type, Dictionary<string, Value> attrs, string? parent = null)
{
    var ops = new List<Operation> { new CreateElement { Alias = "$x", Attrs = attrs, SystemAttrs = { ["type_name"] = type } } };
    if (parent is not null) ops.Add(new Include { Parent = parent, Child = "$x" });
    return (await Commit(ops.ToArray())).Created["$x"];
}

async Task<string> Student(string name, int course, string? dept, string group, string? email = null, string? phone = null)
{
    var attrs = new Dictionary<string, Value> { ["name"] = name, ["course"] = course };
    if (email is not null) attrs["email"] = email;
    if (phone is not null) attrs["телефон"] = phone;
    var s = await Create("Student", attrs, dept);
    await Commit(new CreateEdge { Source = s, Target = group, Attrs = { ["label"] = "учится в" } });
    return s;
}

DateTimeOffset D(string date) => DateTimeOffset.Parse(date + "T00:00:00Z");

if (args.Contains("--trace-card"))
{
    await TraceCardAsync();
    return;
}

async Task Assignment(string teacher, string name, string from, string to)
{
    var a = await Create("Назначение", new() { ["name"] = name, ["действует_с"] = D(from), ["действует_по"] = D(to) });
    await Commit(new CreateEdge { Source = a, Target = teacher, Attrs = { ["label"] = "назначение" } });
}

// ---------------------------------------------------------------------------------------------- структура

Title("1. Структура: факультет, кафедры, группы");
var faculty = await Create("Факультет", new() { ["name"] = "ИУ" });
var iu5 = await Create("Кафедра", new() { ["name"] = "ИУ5" }, faculty);
var iu6 = await Create("Кафедра", new() { ["name"] = "ИУ6" }, faculty);
var g5 = await Create("Group", new() { ["name"] = "ИУ5-31Б" }, iu5);
var g6 = await Create("Group", new() { ["name"] = "ИУ6-31Б" }, iu6);
var gx = await Create("Group", new() { ["name"] = "Вольнослушатели" });
Console.WriteLine("Факультет ИУ включает кафедры ИУ5 и ИУ6; группа «Вольнослушатели» лежит вне факультета.");

// ---------------------------------------------------------------------------------------------- агенты

Title("2. Агенты создаются из JSON и записываются в метаграф");
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Cards, [iu5]));
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Completeness, [faculty]));
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Conflicts));
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Notifications));
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Cascade));

// Среда агентов — фоновая служба: дальше сценарий только пишет данные, агенты срабатывают сами.
var engine = new RuleEngine(ds, writer);
var host = new AgentHost(engine, ds) { PollInterval = TimeSpan.FromMilliseconds(200) };
await host.StartAsync(CancellationToken.None);
await Settle();
await PrintAgents();

// ---------------------------------------------------------------------------------------------- сценарий

long shownRun = 0;
var shown = new HashSet<string>();
await Report();                                  // на пустых данных агентам делать нечего

Title("3. Пришли данные о студентах");
Console.WriteLine("Иван: ИУ5, 3 курс, всё заполнено. Мария: ИУ5, 1 курс, нет телефона. Анна: ИУ6, 2 курс, нет ни email, ни телефона.");
Console.WriteLine("Сергей: вне факультета, 4 курс, ничего не заполнено.");
await Student("Иван", 3, iu5, g5, "ivan@bmstu.ru", "+7 900 000-00-01");
var maria = await Student("Мария", 1, iu5, g5, "maria@bmstu.ru");
await Student("Анна", 2, iu6, g6);
await Student("Сергей", 4, null, gx);
await Settle();
await Report();
Console.WriteLine("Сергея не тронул ни один агент с областью: он вне факультета. Анна без карточки: «Карточки» работают только над ИУ5.");

Title("4. Мария перешла на 2 курс и указала телефон");
await Commit(new SetAttr { Element = maria, Name = "course", Value = 2 }, new SetAttr { Element = maria, Name = "телефон", Value = "+7 900 000-00-02" });
await Settle();
await Report();
Console.WriteLine("Уведомление о Марии остаётся: оно уже сформировано, а замечание снято.");

Title("5. Назначения преподавателей");
Console.WriteLine("Петров: лекции 01.09–31.12 и практика 01.12–31.01 (пересекаются). Сидорова: осень и зима (не пересекаются).");
var petrov = await Create("Преподаватель", new() { ["name"] = "Петров" });
var sidorova = await Create("Преподаватель", new() { ["name"] = "Сидорова" });
await Assignment(petrov, "лекции ИУ5-31Б", "2026-09-01", "2026-12-31");
await Assignment(petrov, "практика ИУ6-31Б", "2026-12-01", "2027-01-31");
await Assignment(sidorova, "семинары, осень", "2026-09-01", "2026-10-31");
await Assignment(sidorova, "семинары, зима", "2026-11-01", "2026-12-31");
await Settle();
await Report();

Title("6. Второй экземпляр агента «Карточки» с областью ИУ6 добавлен на ходу");
await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Cards, [iu6]).Replace("\"Карточки\"", "\"Карточки ИУ6\""));
await Settle();
await Report();

Title("7. Каскад: два правила, которые переключали бы лампу бесконечно");
await Create("Лампа", new() { ["состояние"] = "вкл" });
await Settle();
await Report(brief: true);

Title("8. Альфа-сеть как фрагмент метаграфа (прочитана из хранилища)");
await PrintAlphaNetwork();

Title("9. Итоги");
var runs = await engine.State.LoadRunsAsync();
Console.WriteLine("Запуски по статусам: " + string.Join(", ", runs.GroupBy(r => r.Status).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")));
var m = engine.Network.Metrics;
Console.WriteLine($"Сеть: правил {m.TotalRules}, альфа-узлов {m.AlphaNodes}, альфа-памятей {m.AlphaMemories}.");
Console.WriteLine($"Обработано изменений {m.Batches}, пересчётов правил {m.AffectedRules} " +
                  $"(в среднем {(double)m.AffectedRules / Math.Max(1, m.Batches):F2} на изменение), шагов соединения {m.JoinChecks}, проверок not {m.NotChecks}.");
if (engine.Problems.Count > 0) Console.WriteLine("Замечания среды: " + string.Join("; ", engine.Problems));

await host.StopAsync(CancellationToken.None);

if (measure)
{
    Title("10. Замер: 1000 правил, сколько из них пересчитывается на одно изменение");
    await Measure();
}

// ---------------------------------------------------------------------------------------------- помощники

void Title(string text)
{
    Console.WriteLine();
    Console.WriteLine("=== " + text);
}

async Task TraceCardAsync()
{
    Title("Почему создаётся одна карточка, когда правило подходит дважды");
    var student = await Create("Student", new() { ["name"] = "Иван", ["course"] = 3 });
    var firstGroup = await Create("Group", new() { ["name"] = "Группа А" });
    var secondGroup = await Create("Group", new() { ["name"] = "Группа Б" });
    await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Json(DemoAgents.Cards));

    // Ведём обычный цикл среды по шагам, чтобы показать очередь между обработкой события и исполнением.
    var tracedEngine = new RuleEngine(ds, writer, new RuleEngineOptions { ProjectAlphaNetwork = false });
    await tracedEngine.InitializeAsync();
    var membership = await Commit(
        new CreateEdge { Source = student, Target = firstGroup, Attrs = { ["label"] = "учится в" } },
        new CreateEdge { Source = student, Target = secondGroup, Attrs = { ["label"] = "учится в" } });
    Console.WriteLine($"1. Изменение #{membership.CommitSeq}: Ивана связали с двумя группами одним пакетом.");

    await tracedEngine.ProcessEventsAsync();
    var matches = tracedEngine.Network.AllActive().ToArray();
    var pending = tracedEngine.Agenda.PendingCount;
    if (matches.Length != 2 || pending != matches.Length)
        throw new InvalidOperationException($"Ожидалось два совпадения в очереди, получено {matches.Length}, ожидают {pending}.");

    string GroupName(Match match) =>
        tracedEngine.Memory.Get(match.Vars["?g"])!.Get("name")!.Text!;

    var names = string.Join(", ", matches.Select(GroupName).Order(StringComparer.Ordinal));
    Console.WriteLine($"2. В очереди {pending} совпадения правила «Карточка студента»: {names}.");

    var (_, activation, _) = await tracedEngine.StepAsync();
    if (activation is null) throw new InvalidOperationException("Очередь не вернула ожидаемое совпадение.");
    var run = (await tracedEngine.State.LoadRunsAsync())
        .Single(r => r.RuleId == activation.RuleId && r.MatchKey == activation.Key && r.TriggerSeq == membership.CommitSeq);
    if (run.Status != RunStatus.Succeeded || run.ResultSeq is not { } resultSeq)
        throw new InvalidOperationException($"Создание карточки завершилось со статусом {run.Status}: {run.Error}");
    Console.WriteLine($"3. Первое срабатывание создало карточку для группы «{GroupName(activation.Match)}» в изменении #{resultSeq}.");

    var other = matches.Single(match => match.Key != activation.Key);
    await tracedEngine.ProcessEventsAsync();
    var cards = (await (await reader.SnapshotAsync()).ListElementsAsync())
        .Count(e => e.Active && e.Get("type_name")?.Text == "Карточка");
    pending = tracedEngine.Agenda.PendingCount;
    var beforeNot = tracedEngine.Network.PositiveCount;
    if (pending != 0 || tracedEngine.Agenda.IsLive(other.RuleId, other.Key) ||
        beforeNot != matches.Length || tracedEngine.Network.AllActive().Any() || cards != 1)
        throw new InvalidOperationException($"Условие «карточки ещё нет» должно блокировать оба совпадения. " +
            $"До проверки условия: {beforeNot}, в очереди: {pending}, карточек: {cards}.");
    Console.WriteLine($"4. Совпадение для группы «{GroupName(other)}» снято с очереди: условие «карточки ещё нет» больше не выполняется.");
    Console.WriteLine($"Итог: карточек в базе — {cards}, действий в очереди — {pending}.");
}

/// Дождаться, пока среда успокоится: событий впереди нет, повестка пуста, шаг не выполняется.
async Task Settle()
{
    var deadline = DateTime.UtcNow.AddSeconds(60);
    for (var quiet = 0; quiet < 3;)
    {
        if (DateTime.UtcNow > deadline) throw new TimeoutException("среда агентов не успокоилась за 60 секунд");
        var idle = !engine.IsBusy && engine.Agenda.PendingCount == 0 && engine.LastSeq >= await reader.MaxCommitSeqAsync() && !engine.IsBusy;
        quiet = idle ? quiet + 1 : 0;
        await Task.Delay(40);
    }
}

async Task PrintAgents()
{
    var snap = await reader.SnapshotAsync();
    var all = await snap.ListElementsAsync();
    var byId = all.ToDictionary(e => e.Id);
    var scopes = new Dictionary<string, List<string>>();
    foreach (var e in all.Where(e => e.Active && e.Kind == "edge" && e.Get("kind")?.Text == "scope"))
        if (await snap.GetEdgeAsync(e.Id) is { } edge)
            (scopes.TryGetValue(edge.SourceId, out var l) ? l : scopes[edge.SourceId] = new()).Add(byId[edge.TargetId].Get("name")?.Text ?? edge.TargetId);
    foreach (var a in all.Where(e => e.Active && e.Get("kind")?.Text == "agent").OrderBy(e => e.Get("name")?.Text, StringComparer.Ordinal))
    {
        var rules = (await snap.GetElementsAsync(await snap.GetChildrenAsync(a.Id))).Where(r => r.Get("kind")?.Text == "rule")
            .OrderBy(r => r.Get("order")?.Text).Select(r => r.Get("name")?.Text);
        var scope = scopes.TryGetValue(a.Id, out var roots) ? "область: " + string.Join(", ", roots) : "область: весь граф";
        Console.WriteLine($"  {a.Get("name")?.Text} ({scope}). Правила: {string.Join("; ", rules)}");
    }
}

/// Что сделала среда с прошлого отчёта: новые запуски из журнала и новые результаты в графе.
async Task Report(bool brief = false)
{
    var snap = await reader.SnapshotAsync();
    var all = await snap.ListElementsAsync();
    var byId = all.ToDictionary(e => e.Id);
    var agentOf = new Dictionary<string, string>();
    foreach (var a in all.Where(e => e.Get("kind")?.Text == "agent"))
        foreach (var child in await snap.GetChildrenAsync(a.Id))
            agentOf[child] = a.Get("name")?.Text ?? a.Id;

    var fresh = (await engine.State.LoadRunsAsync()).Where(r => r.RunId > shownRun).ToList();
    if (fresh.Count == 0) Console.WriteLine("  запусков нет");
    foreach (var run in brief && fresh.Count > 4 ? fresh.Take(2).Concat(fresh.TakeLast(2)) : fresh)
    {
        if (brief && fresh.Count > 4 && run == fresh[^2]) Console.WriteLine($"  … ещё {fresh.Count - 4} таких же запусков …");
        var rule = byId.TryGetValue(run.RuleId, out var r) ? r.Get("name")?.Text : run.RuleId;
        var agent = agentOf.GetValueOrDefault(run.RuleId, "?");
        var tail = run.Status == RunStatus.Succeeded ? $"результат записан в commit_seq={run.ResultSeq}" : $"причина: {run.Error}";
        Console.WriteLine($"  запуск #{run.RunId}: [{agent}] «{rule}», {run.Status}, глубина каскада {run.CascadeDepth}, {tail}");
    }
    if (fresh.Count > 0) shownRun = fresh[^1].RunId;

    foreach (var e in all.Where(e => e.Kind == "vertex").OrderBy(e => e.Get("type_name")?.Text, StringComparer.Ordinal).ThenBy(e => e.Get("name")?.Text ?? e.Get("студент")?.Text ?? e.Get("кому")?.Text, StringComparer.Ordinal).ThenBy(e => e.Get("текст")?.Text, StringComparer.Ordinal))
    {
        var line = e.Get("type_name")?.Text switch
        {
            "Карточка" => $"карточка: {e.Get("name")?.Text}, группа {e.Get("group")?.Text}",
            "Замечание" => $"замечание: {e.Get("студент")?.Text}, {e.Get("текст")?.Text}",
            "Конфликт" => $"конфликт: {e.Get("преподаватель")?.Text}, «{e.Get("первое")?.Text}» и «{e.Get("второе")?.Text}»",
            "Уведомление" => $"уведомление: {e.Get("тема")?.Text}, кому {e.Get("кому")?.Text}" +
                             (e.Get("текст")?.Text is { } t ? $", {t}" : "") + $", статус {e.Get("статус")?.Text}",
            _ => null,
        };
        if (line is null) continue;
        var key = e.Id + (e.Active ? "+" : "-");
        if (!shown.Add(key)) continue;
        if (e.Active) Console.WriteLine("  + " + line);
        else if (shown.Contains(e.Id + "+")) Console.WriteLine("  − снято " + line);
    }
}

async Task PrintAlphaNetwork()
{
    var snap = await reader.SnapshotAsync();
    var all = (await snap.ListElementsAsync()).Where(e => e.Active).ToList();
    var byId = all.ToDictionary(e => e.Id);
    var agentOf = new Dictionary<string, string>();
    foreach (var a in all.Where(e => e.Get("kind")?.Text == "agent"))
        foreach (var child in await snap.GetChildrenAsync(a.Id))
            agentOf[child] = a.Get("name")?.Text ?? a.Id;
    var users = new Dictionary<string, List<string>>();             // память → правила, которые её читают
    foreach (var e in all.Where(e => e.Kind == "edge" && e.Get("kind")?.Text == AlphaProjector.KindUses))
        if (await snap.GetEdgeAsync(e.Id) is { } edge && byId.TryGetValue(edge.SourceId, out var rule))
            (users.TryGetValue(edge.TargetId, out var l) ? l : users[edge.TargetId] = new()).Add($"{agentOf.GetValueOrDefault(rule.Id, "?")} / {rule.Get("name")?.Text}");

    var root = all.Single(e => e.Get("kind")?.Text == AlphaProjector.KindNetwork);
    var counts = all.Where(e => e.SystemAttrs.Contains("kind")).GroupBy(e => e.Get("kind")!.Text!).ToDictionary(g => g.Key, g => g.Count());
    Console.WriteLine($"Элементов фрагмента: узлов {counts.GetValueOrDefault(AlphaProjector.KindNode)}, памятей {counts.GetValueOrDefault(AlphaProjector.KindMemory)}, " +
                      $"рёбер «правило читает память» {counts.GetValueOrDefault(AlphaProjector.KindUses)}.");
    await Walk(root, "");

    async Task Walk(ElementInfo node, string indent)
    {
        var kind = node.Get("kind")?.Text;
        if (kind == AlphaProjector.KindMemory)
        {
            var who = users.TryGetValue(node.Id, out var l) ? string.Join("; ", l.Order(StringComparer.Ordinal)) : "никто";
            Console.WriteLine($"{indent}[память] читают: {who}");
            return;
        }
        var title = node.Get("name")?.Text;
        if (node.Get("scope")?.Text is { } scopeKey)       // у узла видимости записаны корни области: показываем их имена
            title += " (" + string.Join(", ", scopeKey.Split(',').Select(id => byId.TryGetValue(id, out var r) ? r.Get("name")?.Text : id)) + ")";
        Console.WriteLine(indent + title);
        var children = (await snap.GetElementsAsync(await snap.GetChildrenAsync(node.Id))).Where(c => c.Active)
            .OrderBy(c => c.Get("kind")?.Text == AlphaProjector.KindMemory ? 0 : 1).ThenBy(c => c.Get(AlphaProjector.KeyAttr)?.Text, StringComparer.Ordinal);
        foreach (var c in children) await Walk(c, indent + "  ");
    }
}

/// Замер из раздела 12.10: 1000 сгенерированных правил, 1500 изменений, считаем только сопоставление.
/// Проекция альфа-сети выключена, чтобы мерить сеть, а не запись фрагмента в хранилище.
async Task Measure()
{
    var bench = new RuleEngine(ds, writer, new RuleEngineOptions { ProjectAlphaNetwork = false });
    await bench.InitializeAsync();
    var before = bench.Network.Rules.Count;
    await AgentCatalog.CreateAgentAsync(writer, DemoAgents.Generated());
    var sw = Stopwatch.StartNew();
    await bench.ProcessEventsAsync();
    var added = bench.Network.Rules.Count - before;
    Console.WriteLine($"Добавлено правил: {added}, компиляция и включение в сеть {sw.Elapsed.TotalMilliseconds / added:F2} мс на правило.");

    const int changes = 1500;
    var rnd = new Random(7);
    var ids = new List<string>();
    for (var i = 0; i < changes; i++)
    {
        if (ids.Count < 100 || rnd.Next(3) == 0)
            ids.Add(await Create($"T{rnd.Next(50)}", new() { [$"a{rnd.Next(4)}"] = rnd.Next(50) }));
        else
            await Commit(new SetAttr { Element = ids[rnd.Next(ids.Count)], Name = $"a{rnd.Next(4)}", Value = rnd.Next(50) });
    }
    var bm = bench.Network.Metrics;
    var (affected0, batches0) = (bm.AffectedRules, bm.Batches);
    sw.Restart();
    await bench.ProcessEventsAsync();
    sw.Stop();
    var batches = bm.Batches - batches0;
    Console.WriteLine($"Правил в сети {bm.TotalRules}, изменений {batches}: пересчитано в среднем {(double)(bm.AffectedRules - affected0) / batches:F2} правила на изменение " +
                      $"(перебор проверял бы все {bm.TotalRules}).");
    Console.WriteLine($"Сопоставление {sw.Elapsed.TotalMilliseconds / batches:F2} мс на изменение, активных совпадений {bench.Network.AllActive().Count()}.");
    Console.WriteLine("Активации сгенерированных правил не исполнялись: замер относится только к сопоставлению.");
}
