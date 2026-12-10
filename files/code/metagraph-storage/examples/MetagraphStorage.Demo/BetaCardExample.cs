using System.Text.Json;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.Demo;

internal static class BetaCardExample
{
    // Replay the matching part of the ordinary cards.json example. No database or action executor.
    public static void Run(TextWriter output)
    {
        var agent = RuleParser.ParseAgent(DemoAgents.Json(DemoAgents.Cards));
        var rule = agent.Rules.Single();
        var memory = new WorkingMemory();
        memory.Apply(0, [
            .. Vertex("ivan", "Student"), Attr("ivan", "course", Value.Int(3)),
            .. Vertex("group-a", "Group"), .. Vertex("group-b", "Group")
        ]);
        var baseline = new RuleNetwork(memory);
        baseline.FillNew([baseline.Compile("cards", "example", agent, rule, 0)]);
        var beta = new CorrelatedAbsenceRule(memory, agent, rule);
        var reference = new ReferenceRule("cards", rule, [], agent.System);
        long sequence = 0;
        Check("Старт", 0, 0, 0);
        Replay("Ивана связали с двумя группами", 2, 0, 2,
            [.. Membership("a", "group-a"), .. Membership("b", "group-b")]);
        Replay("Добавлена карточка со ссылкой на Ивана", 2, 1, 0,
            [.. Vertex("card", "Карточка"), .. Edge("owner", "card", "ivan"), .. Edge("group", "card", "group-a")]);
        Replay("Связь карточки с Иваном отключена", 2, 0, 2, [Event("ElementDisabled", new { id = "owner" })]);
        output.WriteLine("Ключи совпадений после каждого пакета сверены с основной сетью и независимым полным поиском.");

        void Replay(string caption, int candidates, int blockers, int active, OutboxEvent[] events)
        {
            var change = memory.Apply(++sequence, events);
            baseline.Apply(change);
            beta.Apply(change);
            Check(caption, candidates, blockers, active);
        }

        void Check(string caption, int candidates, int blockers, int active)
        {
            var all = FullMatcher.ComputeAsync(memory, [reference]).GetAwaiter().GetResult();
            if (beta.CandidateCount != candidates || beta.BlockerCount != blockers || beta.ActiveKeys.Count != active
                || !beta.ActiveKeys.SetEquals(baseline.ActiveMatches("cards").Keys) || !beta.ActiveKeys.SetEquals(all["cards"]))
                throw new InvalidOperationException($"Расхождение на шаге {sequence} ({caption}).");
            output.WriteLine($"{sequence}. {caption}. Кандидатов: {beta.CandidateCount}, блокирующих совпадений: {beta.BlockerCount}, активных: {beta.ActiveKeys.Count}.");
        }
    }

    private static OutboxEvent[] Vertex(string id, string type) =>
        [Event("ElementAdded", new { id, kind = "vertex" }), Attr(id, "type_name", Value.Str(type), system: true)];

    private static OutboxEvent[] Edge(string id, string from, string to) =>
        [Event("ElementAdded", new { id, kind = "edge" }),
         Event("LinkAdded", new { id1 = id, id2 = from, linktype = LinkTypes.EdgeSource }),
         Event("LinkAdded", new { id1 = id, id2 = to, linktype = LinkTypes.EdgeTarget })];

    private static OutboxEvent[] Membership(string id, string group) =>
        [.. Edge(id, "ivan", group), Attr(id, "label", Value.Str("учится в"))];

    private static OutboxEvent Attr(string element, string name, Value value, bool system = false) =>
        Event("AttributeChanged", new { element, name, system, @new = value });

    private static OutboxEvent Event(string kind, object payload) =>
        new(0, 0, DateTime.UnixEpoch, kind, "user", "beta-card", null, 0, JsonSerializer.SerializeToElement(payload));
}
