using System.Text.Json;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

public sealed class CorrelatedAbsenceTests
{
    [Fact]
    public async Task Only_the_last_blocker_for_the_same_outer_vertex_releases_a_match()
    {
        var graph = new WorkingMemory();
        graph.Apply(0, [
            .. Vertex("a", "Item"), .. Vertex("b", "Item"), .. Vertex("x", "Hold"), .. Vertex("y", "Hold"),
            .. Edge("old", "x", "a")
        ]);
        var pattern = new Pattern([new("?i", "Item", [])], [], [],
            [new NegBlock([new("?h", "Hold", [])], [new(null, LinkVar.Edge, "?h", "?i", [])], [])]);
        var rule = new RuleDef("Ready", 0, pattern, [], "");
        var agent = new AgentDef("Example", AgentDef.Direct, true, [rule], "");
        var beta = new CorrelatedAbsenceRule(graph, agent, rule);
        var reference = new ReferenceRule("ready", rule, [], false);
        long sequence = 0;
        await AssertActive("b");
        Apply(Edge("second", "y", "a"));
        await AssertActive("b");
        Apply([Disable("old"), .. Edge("also-b", "x", "b")]);
        await AssertActive();
        Apply([Disable("second"), .. Edge("replacement", "x", "a")]);
        await AssertActive();
        Apply([Disable("replacement")]);
        await AssertActive("a");
        Apply([Disable("x"), Disable("a")]);
        await AssertActive("b");

        void Apply(OutboxEvent[] batch)
        {
            beta.Apply(graph.Apply(++sequence, batch));
        }

        async Task AssertActive(params string[] ids)
        {
            var actual = beta.ActiveKeys.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(ids.Select(id => $"?i={id}"), actual);
            var all = await FullMatcher.ComputeAsync(graph, [reference]);
            Assert.True(beta.ActiveKeys.SetEquals(all["ready"]));
        }
    }

    private static OutboxEvent[] Vertex(string id, string type) =>
        [Event("ElementAdded", new { id, kind = "vertex" }),
         Event("AttributeChanged", new { element = id, name = "type_name", system = true, @new = Value.Str(type) })];

    private static OutboxEvent[] Edge(string id, string from, string to) =>
        [Event("ElementAdded", new { id, kind = "edge" }),
         Event("LinkAdded", new { id1 = id, id2 = from, linktype = LinkTypes.EdgeSource }),
         Event("LinkAdded", new { id1 = id, id2 = to, linktype = LinkTypes.EdgeTarget })];

    private static OutboxEvent Disable(string id) => Event("ElementDisabled", new { id });
    private static OutboxEvent Event(string kind, object payload) =>
        new(0, 0, DateTime.UnixEpoch, kind, "user", "test", null, 0, JsonSerializer.SerializeToElement(payload));
}
