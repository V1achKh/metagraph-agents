using System.Net;
using System.Text;
using System.Text.Json;
using MetagraphAgents.CentralApi;

namespace MetagraphStorage.Tests;

public sealed class CentralApiTests
{
    private const string RootId = "Atom#10";
    private const string AgentId = "assembly-agent";
    private const string HeadPath = "/api/v1/revisions/head";
    private const string ProposalsPath = "/api/v1/proposals";
    private const string RuleName = "Собрать результат";
    private static string DirectAgent => AssemblyAgent.Replace("\"proposal\"", "\"direct\"", StringComparison.Ordinal);

    private const string AssemblyAgent = """
        {
          "name": "Сборка",
          "mode": "proposal",
          "rules": [{
            "name": "Собрать результат",
            "pattern": {
              "nodes": [
                { "var": "?bundle", "type_name": "Bundle" },
                { "var": "?a", "type_name": "InputA" },
                { "var": "?b", "type_name": "InputB" }
              ],
              "links": [
                { "kind": "include", "from": "?bundle", "to": "?a" },
                { "kind": "include", "from": "?bundle", "to": "?b" }
              ]
            },
            "ops": [
              { "op": "create_element", "type_name": "Result", "as": "?result", "attrs": { "amount": "?a.amount" } },
              { "op": "include", "parent": "?result", "child": "?a" },
              { "op": "include", "parent": "?result", "child": "?b" }
            ]
          }]
        }
        """;

    [Fact]
    public async Task Proposal_uses_snapshot_revision_and_folds_members_into_a_single_create()
    {
        using var handler = new ScriptedHandler(
            Head(42), Subgraph(42), Proposal("Pending", 42, HttpStatusCode.Created),
            new(HttpMethod.Post, $"{ProposalsPath}/proposal-1/decision", """
                { "proposalId": "proposal-1", "status": "Approved", "baseRevision": 42,
                  "committedRevision": 43, "operations": [] }
                """));
        using var http = CreateHttpClient(handler);
        var client = new CentralApiClient(http);
        var runtime = new CentralAgentRuntime(client);

        var evaluation = await runtime.ProposeAsync(RootId, AgentId, AssemblyAgent);

        Assert.Equal(42UL, evaluation.Revision);
        Assert.Equal(1, evaluation.MatchCount);
        Assert.Equal(RuleName, evaluation.RuleName);
        Assert.NotNull(evaluation.Proposal);
        Assert.Equal("Pending", evaluation.Proposal.Status);
        Assert.Equal(3, handler.Requests.Count);
        AssertAssemblyProposal(handler.Requests[2], 42, "Atom#12");

        var decision = await client.DecideProposalAsync(evaluation.Proposal.ProposalId,
            new CentralProposalDecision(true, "reviewer", "Проверено"));

        Assert.Equal("Approved", decision.Status);
        Assert.Equal(43UL, decision.CommittedRevision);
        var body = handler.Requests[3];
        Assert.True(body.GetProperty("approve").GetBoolean());
        Assert.Equal("reviewer", body.GetProperty("reviewer").GetString());
        Assert.Equal("Проверено", body.GetProperty("comment").GetString());
        handler.AssertComplete();
    }

    [Fact]
    public async Task Watch_ignores_baseline_match_and_proposes_only_the_new_match()
    {
        using var handler = new ScriptedHandler(Head(42), Subgraph(42), Head(42), Head(43),
            Subgraph(43, secondInputB: true), Proposal("Pending", 43, HttpStatusCode.Created));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var evaluation = await runtime.WatchAsync(RootId, AgentId, AssemblyAgent,
            TimeSpan.FromMilliseconds(1), ct: timeout.Token);

        Assert.Equal(43UL, evaluation.Revision);
        Assert.NotNull(evaluation.Proposal);
        AssertAssemblyProposal(handler.Requests[5], 43, "Atom#13");
        handler.AssertComplete();
    }

    [Fact]
    public async Task New_alias_in_edge_mutation_is_rejected_before_proposal_submission()
    {
        var agent = AssemblyAgent.Replace("""{ "op": "include", "parent": "?result", "child": "?b" }""",
            """{ "op": "create_edge", "from": "?result", "to": "?b" }""", StringComparison.Ordinal);
        using var handler = new ScriptedHandler(Head(42), Subgraph(42));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));

        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.ProposeAsync(RootId, AgentId, agent));

        handler.AssertComplete();
    }

    [Fact]
    public async Task Disabled_contains_overrides_children_and_older_active_link()
    {
        using var handler = new ScriptedHandler(Head(42), Subgraph(42, disabledContains: true));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));

        var evaluation = await runtime.ProposeAsync(RootId, AgentId, AssemblyAgent);

        Assert.Equal(0, evaluation.MatchCount);
        Assert.Null(evaluation.Proposal);
        handler.AssertComplete();
    }

    [Fact]
    public async Task Attribute_update_targets_the_existing_element_and_serializes_a_typed_literal()
    {
        const string agent = """
            {
              "name": "Маркировка", "mode": "proposal",
              "rules": [{
                "pattern": { "nodes": [{ "var": "?a", "type_name": "InputA" }] },
                "ops": [{ "op": "set_attr", "element": "?a", "name": "processed", "value": true }]
              }]
            }
            """;
        using var handler = new ScriptedHandler(Head(42), Subgraph(42), Proposal("Pending", 42, HttpStatusCode.Created));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));

        await runtime.ProposeAsync(RootId, AgentId, agent);

        var operation = Assert.Single(handler.Requests[2].GetProperty("operations").EnumerateArray());
        Assert.Equal("UpdateElement", operation.GetProperty("operationType").GetString());
        Assert.Equal("Atom#11", operation.GetProperty("targetId").GetString());
        var processed = operation.GetProperty("payload").GetProperty("setAttributes").GetProperty("processed");
        Assert.Equal("bool", processed.GetProperty("dataType").GetString());
        Assert.True(processed.GetProperty("value").GetBoolean());
        handler.AssertComplete();
    }

    [Fact]
    public async Task Decision_conflict_is_returned_to_the_caller_without_retry()
    {
        using var handler = new ScriptedHandler(new ScriptedResponse(HttpMethod.Post,
            $"{ProposalsPath}/proposal-1/decision", "{}", HttpStatusCode.Conflict));
        using var http = CreateHttpClient(handler);
        var client = new CentralApiClient(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DecideProposalAsync("proposal-1", new CentralProposalDecision(true, "reviewer")));

        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        handler.AssertComplete();
    }

    [Fact]
    public async Task Direct_create_rechecks_head_and_posts_the_element_request()
    {
        using var handler = new ScriptedHandler(Head(42), Subgraph(42), Head(42),
            new(HttpMethod.Post, "/api/v1/elements", """{ "id": "Atom#20", "revision": 43 }""", HttpStatusCode.Created));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));

        var creation = await runtime.ApplyCreateAsync(RootId, AgentId, DirectAgent);

        Assert.NotNull(creation.Element);
        Assert.Equal("Atom#20", creation.Element.Id);
        Assert.Equal(43UL, creation.Element.Revision);
        AssertAssemblyPayload(handler.Requests[3], "Atom#12");
        Assert.Equal(AgentId, handler.Requests[3].GetProperty("author").GetString());
        handler.AssertComplete();
    }

    [Fact]
    public async Task Direct_create_stops_if_head_changes_before_submission()
    {
        using var handler = new ScriptedHandler(Head(42), Subgraph(42), Head(43));
        using var http = CreateHttpClient(handler);
        var runtime = new CentralAgentRuntime(new CentralApiClient(http));

        await Assert.ThrowsAsync<PreconditionFailedException>(() => runtime.ApplyCreateAsync(RootId, AgentId, DirectAgent));

        handler.AssertComplete();
    }

    [Fact]
    public async Task Element_and_event_reads_preserve_unsigned_revision_and_escape_identifier()
    {
        const ulong revision = 9_223_372_036_854_775_808UL;
        using var handler = new ScriptedHandler(
            new(HttpMethod.Get, "/api/v1/elements/Atom%2310?revision=9223372036854775808&includeChildren=true&includeLinks=true", """
                { "id": "Atom#10", "kind": "Atom", "type": "Bundle", "revision": 9223372036854775808,
                  "attributes": {}, "children": ["Atom#11"], "links": [] }
                """),
            new(HttpMethod.Get, "/api/v1/events/stream?sinceRevision=9223372036854775808", """
                [{ "eventId": "evt-1", "revision": 9223372036854775809, "eventType": "ElementUpdated",
                   "timestampUtc": "2026-12-09T00:00:00Z", "subjectId": "Atom#10" }]
                """));
        using var http = CreateHttpClient(handler);
        var client = new CentralApiClient(http);

        var element = await client.GetElementAsync(RootId, revision);
        var events = await client.GetEventsAsync(revision);

        Assert.Equal(RootId, element.Id);
        Assert.Equal(revision, element.Revision);
        Assert.Equal(new[] { "Atom#11" }, element.Children);
        var storageEvent = Assert.Single(events);
        Assert.Equal(revision + 1, storageEvent.Revision);
        Assert.Equal("ElementUpdated", storageEvent.EventType);
        Assert.Equal(RootId, storageEvent.SubjectId);
        handler.AssertComplete();
    }

    private static void AssertAssemblyProposal(JsonElement body, ulong revision, string inputB)
    {
        Assert.Equal(AgentId, body.GetProperty("agentId").GetString());
        Assert.Equal(revision, body.GetProperty("baseRevision").GetUInt64());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("reason").GetString()));
        var operation = Assert.Single(body.GetProperty("operations").EnumerateArray());
        Assert.Equal("CreateElement", operation.GetProperty("operationType").GetString());
        Assert.False(operation.TryGetProperty("targetId", out _));
        var payload = operation.GetProperty("payload");
        Assert.Equal(new[] { "attributes", "children", "type" },
            payload.EnumerateObject().Select(property => property.Name).Order());
        AssertAssemblyPayload(payload, inputB);
    }

    private static void AssertAssemblyPayload(JsonElement payload, string inputB)
    {
        Assert.Equal("Result", payload.GetProperty("type").GetString());
        var amount = payload.GetProperty("attributes").GetProperty("amount");
        Assert.Equal("int64", amount.GetProperty("dataType").GetString());
        Assert.Equal(17L, amount.GetProperty("value").GetInt64());
        Assert.Equal(new[] { "Atom#11", inputB },
            payload.GetProperty("children").EnumerateArray().Select(child => child.GetString()).Order());
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler handler) => new(handler, disposeHandler: false)
    {
        BaseAddress = new Uri("https://central.example/")
    };

    private static ScriptedResponse Head(ulong revision) => new(HttpMethod.Get, HeadPath,
        $$"""{ "revision": {{revision}}, "committedAtUtc": "2026-12-09T00:00:00Z" }""");

    private static ScriptedResponse Proposal(string status, ulong revision, HttpStatusCode code) => new(HttpMethod.Post,
        ProposalsPath, $$"""{ "proposalId": "proposal-1", "status": "{{status}}", "baseRevision": {{revision}}, "operations": [] }""", code);

    private static ScriptedResponse Subgraph(ulong revision, bool disabledContains = false, bool secondInputB = false)
    {
        var children = secondInputB ? new[] { "Atom#11", "Atom#12", "Atom#13" } : new[] { "Atom#11", "Atom#12" };
        var elements = children.Prepend(RootId).Select(id => new
        {
            id,
            kind = "Atom",
            type = id switch
            {
                RootId => "Bundle",
                "Atom#11" => "InputA",
                _ => "InputB"
            },
            revision,
            attributes = id == "Atom#11"
                ? new Dictionary<string, object> { ["amount"] = new { dataType = "int64", value = 17L } }
                : new Dictionary<string, object>(),
            children = id == RootId ? children : Array.Empty<string>()
        });
        var links = disabledContains
            ? new[]
            {
                new { kind = "Contains", fromId = RootId, toId = "Atom#12", active = true, revision = revision - 1 },
                new { kind = "Contains", fromId = RootId, toId = "Atom#12", active = false, revision }
            }
            : [];
        var body = JsonSerializer.Serialize(new { rootId = RootId, revision, elements, links });
        return new(HttpMethod.Get,
            $"/api/v1/elements/Atom%2310/subgraph?revision={revision}&maxDepth=10&followContainment=true&followEdges=true", body);
    }

    private sealed record ScriptedResponse(HttpMethod Method, string Path, string Body, HttpStatusCode Status = HttpStatusCode.OK);

    private sealed class ScriptedHandler(params ScriptedResponse[] responses) : HttpMessageHandler
    {
        private readonly Queue<ScriptedResponse> _responses = new(responses);
        public List<JsonElement> Requests { get; } = [];

        public void AssertComplete() => Assert.Empty(_responses);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(_responses.TryDequeue(out var response), $"Лишний HTTP-запрос: {request.Method} {request.RequestUri}");
            Assert.Equal(response.Method, request.Method);
            Assert.Equal(response.Path, request.RequestUri!.PathAndQuery);
            var body = request.Content is null ? default : JsonSerializer.Deserialize<JsonElement>(
                await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(body);
            return new HttpResponseMessage(response.Status)
            {
                Content = new StringContent(response.Body, Encoding.UTF8, "application/json")
            };
        }
    }
}
