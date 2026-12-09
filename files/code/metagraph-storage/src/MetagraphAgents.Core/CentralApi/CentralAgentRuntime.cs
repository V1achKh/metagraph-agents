using System.Globalization;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;
using MetagraphStorage;

namespace MetagraphAgents.CentralApi;

public sealed record CentralEvaluation(ulong Revision, int MatchCount, string? RuleName, CentralProposal? Proposal);

public sealed record CentralCreation(ulong Revision, int MatchCount, string? RuleName, CentralElementMutation? Element);

/// <summary>Evaluates JSON rules over a revision-pinned API subgraph and submits at most one activation per call.</summary>
public sealed class CentralAgentRuntime(CentralApiClient client)
{
    public async Task<CentralEvaluation> ProposeAsync(string rootId, string agentId, string agentJson,
        int maxDepth = 10, CancellationToken ct = default)
    {
        var agent = ReadAgent(agentId, agentJson);
        var revision = await client.GetHeadAsync(ct);
        var evaluation = await ReadMatchesAsync(rootId, agentId, agent, revision, maxDepth, ct);
        return await SubmitAsync(agentId, revision, evaluation, previous: null, ct);
    }

    /// <summary>Polls the head and proposes the first match newly visible after the initial snapshot.</summary>
    public async Task<CentralEvaluation> WatchAsync(string rootId, string agentId, string agentJson, TimeSpan pollInterval,
        int maxDepth = 10, CancellationToken ct = default)
    {
        if (pollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));
        var agent = ReadAgent(agentId, agentJson);
        var revision = await client.GetHeadAsync(ct);
        var previous = (await ReadMatchesAsync(rootId, agentId, agent, revision, maxDepth, ct)).Keys();

        while (true)
        {
            await Task.Delay(pollInterval, ct);
            var head = await client.GetHeadAsync(ct);
            if (head == revision) continue;
            if (head < revision)
                throw new InvalidDataException($"Ревизия центрального хранилища уменьшилась с {revision} до {head}.");

            var current = await ReadMatchesAsync(rootId, agentId, agent, head, maxDepth, ct);
            var result = await SubmitAsync(agentId, head, current, previous, ct);
            if (result.Proposal is not null) return result;
            previous = current.Keys();
            revision = head;
        }
    }

    /// <summary>Direct test scenario: one documented atomic creation request, with existing children.</summary>
    public async Task<CentralCreation> ApplyCreateAsync(string rootId, string agentId, string agentJson,
        int maxDepth = 10, CancellationToken ct = default)
    {
        var agent = ReadAgent(agentId, agentJson);
        if (agent.Mode == AgentDef.Proposal)
            throw new NotSupportedException("Агент с mode=proposal запускается командой propose или watch.");
        var revision = await client.GetHeadAsync(ct);
        var evaluation = await ReadMatchesAsync(rootId, agentId, agent, revision, maxDepth, ct);
        if (evaluation.TakeNext(previous: null) is not { } activation)
            return new CentralCreation(revision, evaluation.Matches.Count, null, null);

        var changeSet = Build(evaluation.Memory, activation);
        var operations = CentralProposalBuilder.Translate(changeSet);
        if (operations.Count != 1 || operations[0].Payload is not CentralCreateElement element)
            throw new NotSupportedException("Прямой сценарий поддерживает одно атомарное создание элемента с уже существующими детьми.");
        if (await client.GetHeadAsync(ct) != revision)
            throw new PreconditionFailedException($"Ревизия {revision} устарела до отправки запроса создания.");

        var result = await client.CreateElementAsync(element with { Author = agentId, Comment = changeSet.Reason }, ct);
        return new CentralCreation(revision, evaluation.Matches.Count, activation.Rule.Def.Name, result);
    }

    private static AgentDef ReadAgent(string agentId, string agentJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var agent = RuleParser.ParseAgent(agentJson);
        if (agent.System || agent.ScopeRoots.Count > 0)
            throw new NotSupportedException("В HTTP-режиме область задаётся корнем подграфа; системный каталог агентов остаётся в локальном режиме.");
        var links = agent.Rules.SelectMany(rule => rule.Pattern.Links.Concat(rule.Pattern.Nots.SelectMany(block => block.Links)));
        if (links.Any(link => link.Kind == LinkVar.Edge && (link.Where.Count > 0 || link.EdgeTypeName is not null)))
            throw new NotSupportedException("DTO связи API не содержит прикладного типа и атрибутов ребра для проверки в шаблоне.");
        return agent;
    }

    private async Task<SnapshotMatches> ReadMatchesAsync(string rootId, string agentId, AgentDef agent,
        ulong revision, int maxDepth, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootId);
        var subgraph = await client.GetSubgraphAsync(rootId, revision, maxDepth, ct);
        if (subgraph.Revision != revision)
            throw new InvalidDataException($"Запрошена ревизия {revision}, а API вернул снимок на ревизии {subgraph.Revision}.");
        // The API also accepts a decimal GepId in the path and may return its string form.
        if (!StringComparer.Ordinal.Equals(subgraph.RootId, rootId)
            && !ulong.TryParse(rootId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException($"Запрошен корень '{rootId}', а API вернул '{subgraph.RootId}'.");

        var memory = new WorkingMemory();
        await memory.LoadAsync(new CentralGraphSnapshot(subgraph));
        var network = new RuleNetwork(memory);
        var rules = agent.Enabled
            ? agent.Rules.Select((rule, order) => network.Compile(order.ToString(CultureInfo.InvariantCulture), agentId, agent, rule, order)).ToArray()
            : [];
        return new SnapshotMatches(memory, network, network.FillNew(rules).Activated);
    }

    private static ChangeSet Build(WorkingMemory memory, Activation activation) =>
        ActivationExecutor.BuildChangeSet(memory, activation, depth: 1, protectSystemElements: true, attachCreatedToScope: false);

    private async Task<CentralEvaluation> SubmitAsync(string agentId, ulong revision, SnapshotMatches evaluation,
        HashSet<(string Rule, string Key)>? previous, CancellationToken ct)
    {
        if (evaluation.TakeNext(previous) is not { } activation)
            return new CentralEvaluation(revision, evaluation.Matches.Count, null, null);

        var changeSet = Build(evaluation.Memory, activation);
        var request = new CentralProposalRequest(agentId, revision, changeSet.Reason!, CentralProposalBuilder.Translate(changeSet));
        var proposal = await client.CreateProposalAsync(request, ct);
        return new CentralEvaluation(revision, evaluation.Matches.Count, activation.Rule.Def.Name, proposal);
    }

    private sealed record SnapshotMatches(WorkingMemory Memory, RuleNetwork Network, IReadOnlyList<Match> Matches)
    {
        public HashSet<(string Rule, string Key)> Keys() => Matches.Select(match => (match.RuleId, match.Key)).ToHashSet();

        public Activation? TakeNext(HashSet<(string Rule, string Key)>? previous)
        {
            var agenda = new Agenda();
            foreach (var match in Matches)
                if (previous is null || !previous.Contains((match.RuleId, match.Key)))
                    agenda.Add(new Activation(Network.Rules[match.RuleId], match, TriggerSeq: 0, TriggerChangeSetId: null, TriggerDepth: 0));
            return agenda.TakeNext(DateTime.UtcNow);
        }
    }
}
