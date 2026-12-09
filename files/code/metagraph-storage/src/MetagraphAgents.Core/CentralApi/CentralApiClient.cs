using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MetagraphAgents.CentralApi;

public sealed record CentralSubgraph(string RootId, ulong Revision, IReadOnlyList<CentralElement> Elements,
    IReadOnlyList<CentralLink> Links);

public sealed record CentralElement(string Id, string Kind, string Type, ulong Revision,
    IReadOnlyDictionary<string, CentralLiteral> Attributes, IReadOnlyList<string>? Children = null,
    IReadOnlyList<CentralLink>? Links = null);

public sealed record CentralLiteral(string DataType, JsonElement Value);

public sealed record CentralCreateElement(string Type, IReadOnlyDictionary<string, CentralLiteral> Attributes,
    IReadOnlyList<string> Children, string? Author = null, string? Comment = null);

public sealed record CentralElementMutation(string Id, ulong Revision);

public sealed record CentralLink(string Kind, string FromId, string ToId, bool Active, ulong Revision,
    string? SourcePort = null, string? TargetPort = null);

public sealed record CentralEvent(string EventId, ulong Revision, string EventType, DateTimeOffset TimestampUtc,
    string? SubjectId = null, JsonElement? Payload = null);

public sealed record CentralProposalRequest(string AgentId, ulong BaseRevision, string Reason,
    IReadOnlyList<CentralProposalOperation> Operations, string? SessionId = null);

public sealed record CentralProposalOperation(string OperationType, object Payload, string? TargetId = null);

public sealed record CentralProposalDecision(bool Approve, string Reviewer, string? Comment = null);

public sealed record CentralProposal(string ProposalId, string Status, ulong BaseRevision,
    IReadOnlyList<CentralProposalOperation> Operations, ulong? CommittedRevision = null);

/// <summary>HTTP-клиент центрального метаграфового хранилища. Базовый адрес задаётся в HttpClient.</summary>
public sealed class CentralApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));

    public async Task<ulong> GetHeadAsync(CancellationToken ct = default)
    {
        var head = await SendAsync<HeadRevision>(HttpMethod.Get, "api/v1/revisions/head", ct);
        return head.Revision;
    }

    public Task<CentralSubgraph> GetSubgraphAsync(string rootId, ulong revision, int maxDepth,
        CancellationToken ct = default)
    {
        if (maxDepth is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, "Глубина подграфа должна быть от 1 до 10.");

        var path = FormattableString.Invariant(
            $"api/v1/elements/{Uri.EscapeDataString(rootId)}/subgraph?revision={revision}&maxDepth={maxDepth}&followContainment=true&followEdges=true");
        return SendAsync<CentralSubgraph>(HttpMethod.Get, path, ct);
    }

    public Task<CentralElement> GetElementAsync(string id, ulong revision, CancellationToken ct = default)
    {
        var path = FormattableString.Invariant(
            $"api/v1/elements/{Uri.EscapeDataString(id)}?revision={revision}&includeChildren=true&includeLinks=true");
        return SendAsync<CentralElement>(HttpMethod.Get, path, ct);
    }

    public async Task<IReadOnlyList<CentralEvent>> GetEventsAsync(ulong sinceRevision, CancellationToken ct = default)
    {
        var path = FormattableString.Invariant($"api/v1/events/stream?sinceRevision={sinceRevision}");
        return await SendAsync<CentralEvent[]>(HttpMethod.Get, path, ct);
    }

    public Task<CentralProposal> CreateProposalAsync(CentralProposalRequest request, CancellationToken ct = default) =>
        SendAsync<CentralProposal>(HttpMethod.Post, "api/v1/proposals", ct, request);

    public Task<CentralElementMutation> CreateElementAsync(CentralCreateElement request, CancellationToken ct = default) =>
        SendAsync<CentralElementMutation>(HttpMethod.Post, "api/v1/elements", ct, request);

    public Task<CentralProposal> DecideProposalAsync(string proposalId, CentralProposalDecision decision,
        CancellationToken ct = default) =>
        SendAsync<CentralProposal>(HttpMethod.Post, $"api/v1/proposals/{Uri.EscapeDataString(proposalId)}/decision", ct,
            decision);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, object? body = null)
        where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Центральное хранилище вернуло HTTP {(int)response.StatusCode} при {method} {path}.",
                inner: null, response.StatusCode);

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new HttpRequestException($"Центральное хранилище вернуло пустой JSON при {method} {path}.");
    }

    private sealed record HeadRevision([property: JsonRequired] ulong Revision);
}
