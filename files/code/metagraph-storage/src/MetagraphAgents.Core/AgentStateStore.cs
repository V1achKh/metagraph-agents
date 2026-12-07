using Dapper;
using Npgsql;

namespace MetagraphAgents;

public sealed record ActivationRow(string RuleId, string MatchKey, string State, long CommitSeq);

/// <summary>
/// Служебное состояние среды в PostgreSQL: курсор consumer (consumer_offsets), рефракция (rule_activations),
/// журнал запусков (rule_runs). last_seq обновляется в одной транзакции с рефракцией (раздел 11).
/// </summary>
public sealed class AgentStateStore(NpgsqlDataSource ds, string consumer = "agents-env")
{
    public async Task<long> GetLastSeqAsync()
    {
        await using var c = await ds.OpenConnectionAsync();
        return await c.ExecuteScalarAsync<long?>("SELECT last_seq FROM consumer_offsets WHERE consumer = @consumer", new { consumer }) ?? 0;
    }

    public async Task<List<ActivationRow>> LoadActivationsAsync()
    {
        await using var c = await ds.OpenConnectionAsync();
        return (await c.QueryAsync<ActivationRow>(
            "SELECT rule_id AS RuleId, match_key AS MatchKey, state AS State, commit_seq AS CommitSeq FROM rule_activations")).ToList();
    }

    /// <summary>Продвинуть курсор и записать изменения рефракции одной транзакцией.</summary>
    public async Task AdvanceAsync(long lastSeq, IEnumerable<ActivationRow> upserts, IEnumerable<(string Rule, string Key)> cleared)
    {
        await using var c = await ds.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        foreach (var u in upserts)
            await c.ExecuteAsync(
                @"INSERT INTO rule_activations(rule_id, match_key, state, commit_seq) VALUES (@RuleId, @MatchKey, @State, @CommitSeq)
                  ON CONFLICT (rule_id, match_key) DO UPDATE SET state = EXCLUDED.state, commit_seq = EXCLUDED.commit_seq, fired_at = now()", u, tx);
        foreach (var (rule, key) in cleared)
            await c.ExecuteAsync("DELETE FROM rule_activations WHERE rule_id = @rule AND match_key = @key", new { rule, key }, tx);
        await c.ExecuteAsync(
            @"INSERT INTO consumer_offsets(consumer, last_seq) VALUES (@consumer, @lastSeq)
              ON CONFLICT (consumer) DO UPDATE SET last_seq = GREATEST(consumer_offsets.last_seq, EXCLUDED.last_seq)",
            new { consumer, lastSeq }, tx);
        await tx.CommitAsync();
    }

    public async Task SetStateAsync(string rule, string key, string state)
    {
        await using var c = await ds.OpenConnectionAsync();
        await c.ExecuteAsync("UPDATE rule_activations SET state = @state, fired_at = now() WHERE rule_id = @rule AND match_key = @key",
            new { rule, key, state });
    }

    public async Task RecordRunAsync(string ruleId, string matchKey, long triggerSeq, string status, Guid? changeSetId,
        long? resultSeq, string? error, int cascadeDepth, double durationMs)
    {
        await using var c = await ds.OpenConnectionAsync();
        await c.ExecuteAsync(
            @"INSERT INTO rule_runs(rule_id, match_key, trigger_seq, status, changeset_id, result_seq, error, cascade_depth, duration_ms)
              VALUES (@ruleId, @matchKey, @triggerSeq, @status, @changeSetId, @resultSeq, @error, @cascadeDepth, @durationMs)",
            new { ruleId, matchKey, triggerSeq, status, changeSetId, resultSeq, error, cascadeDepth, durationMs });
    }

    public async Task<List<RunRow>> LoadRunsAsync()
    {
        await using var c = await ds.OpenConnectionAsync();
        return (await c.QueryAsync<RunRow>(
            @"SELECT run_id AS RunId, rule_id AS RuleId, match_key AS MatchKey, trigger_seq AS TriggerSeq, status AS Status,
                     changeset_id AS ChangeSetId, result_seq AS ResultSeq, error AS Error, cascade_depth AS CascadeDepth
              FROM rule_runs ORDER BY run_id")).ToList();
    }
}

public sealed record RunRow(long RunId, string RuleId, string MatchKey, long TriggerSeq, string Status, Guid? ChangeSetId,
    long? ResultSeq, string? Error, int CascadeDepth);
