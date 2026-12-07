using System.Text.Json;
using Dapper;
using Npgsql;

namespace MetagraphStorage;

/// <summary>Момент чтения: последний, время или commit_seq (при едином писателе это одно и то же, раздел 8).</summary>
public readonly record struct AsOf(DateTime? Time = null, long? CommitSeq = null)
{
    public static AsOf Latest => default;
    public static AsOf At(DateTime t) => new(Time: DateTime.SpecifyKind(t, DateTimeKind.Utc));
    public static AsOf Seq(long commitSeq) => new(CommitSeq: commitSeq);
}

/// <param name="Attrs">текущие значения всех атрибутов (системных тоже); снятые (null) в словаре отсутствуют</param>
public sealed record ElementInfo(string Id, string Kind, bool Active, IReadOnlyDictionary<string, Value> Attrs,
    IReadOnlySet<string> SystemAttrs)
{
    public Value? Get(string name) => Attrs.GetValueOrDefault(name);
}

/// <summary>Ребро и его концы на момент снимка (активные связи 1 и 2).</summary>
public sealed record EdgeInfo(string EdgeId, string SourceId, string TargetId);

public sealed record OutboxEvent(long Seq, long CommitSeq, DateTime Time, string EventType, string AuthorKind,
    string AuthorId, Guid? CauseId, int CascadeDepth, JsonElement Payload);

public sealed record CommitInfo(long CommitSeq, Guid ChangeSetId, DateTime Time, string AuthorKind, string AuthorId, Guid? CauseId, int CascadeDepth);

/// <summary>Чтение графа на фиксированный момент. Это то, что среда агентов получает от хранилища
/// вместо /query (раздел 12.6, Join Engine); реализация — прямые запросы к PostgreSQL.</summary>
public interface IGraphSnapshot
{
    /// <summary>Элемент на момент снимка; null — элемента тогда ещё не было. Отключённый возвращается с Active=false.</summary>
    Task<ElementInfo?> GetElementAsync(string id);
    Task<IReadOnlyList<ElementInfo>> GetElementsAsync(IReadOnlyCollection<string> ids);
    /// <summary>Все существовавшие элементы (для полной пересинхронизации и эталонного прогона).</summary>
    Task<IReadOnlyList<ElementInfo>> ListElementsAsync();
    /// <summary>Активные рёбра, у которых <paramref name="nodeId"/> — начало или конец.</summary>
    Task<IReadOnlyList<EdgeInfo>> GetEdgesOfAsync(string nodeId);
    /// <summary>Концы ребра по его id (если рёбро существовало на момент снимка; отключённое тоже возвращается).</summary>
    Task<EdgeInfo?> GetEdgeAsync(string edgeId);
    /// <summary>Все активные рёбра (для эталонного прогона). <paramref name="includeDisabled"/> = true — и отключённые
    /// тоже: так рабочая память среды агентов загружает граф целиком при старте.</summary>
    Task<IReadOnlyList<EdgeInfo>> ListEdgesAsync(bool includeDisabled = false);
    /// <summary>Все активные вложения (родитель, потомок). <paramref name="includeDisabled"/> = true — связи вложения
    /// независимо от того, отключены ли сами элементы.</summary>
    Task<IReadOnlyList<(string Parent, string Child)>> ListInclusionsAsync(bool includeDisabled = false);
    Task<IReadOnlyList<string>> GetChildrenAsync(string id);
    Task<IReadOnlyList<string>> GetParentsAsync(string id);
    /// <summary>Активные элементы, у которых атрибут name сейчас равен value.</summary>
    Task<IReadOnlyList<ElementInfo>> FindByAttrAsync(string name, Value value);
}

public sealed class MetagraphReader(NpgsqlDataSource ds)
{
    public async Task<IGraphSnapshot> SnapshotAsync(AsOf asOf = default)
    {
        DateTime? time = asOf.Time;
        if (asOf.CommitSeq is { } seq)
        {
            time = await QuerySingleAsync<DateTime?>("SELECT commit_time FROM applied_changesets WHERE commit_seq = @seq", new { seq })
                   ?? throw new ArgumentException($"неизвестный commit_seq: {seq}");
            time = DateTime.SpecifyKind(time.Value, DateTimeKind.Utc);
        }
        return new PgSnapshot(ds, time);
    }

    private async Task<T?> QuerySingleAsync<T>(string sql, object p)
    {
        await using var c = await ds.OpenConnectionAsync();
        return await c.QuerySingleOrDefaultAsync<T>(sql, p);
    }

    public Task<long> MaxCommitSeqAsync() => QuerySingleAsync<long?>("SELECT max(commit_seq) FROM applied_changesets", new { })
        .ContinueWith(t => t.Result ?? 0);

    public async Task<IReadOnlyList<OutboxEvent>> ReadEventsAsync(long afterSeq, int limit = 1000)
    {
        await using var c = await ds.OpenConnectionAsync();
        var rows = await c.QueryAsync<EventRow>(
            @"SELECT seq AS Seq, commit_seq AS CommitSeq, time AS Time, event_type AS EventType, author_kind AS AuthorKind,
                     author_id AS AuthorId, cause_id AS CauseId, cascade_depth AS CascadeDepth, payload::text AS Payload
              FROM outbox WHERE seq > @afterSeq ORDER BY seq LIMIT @limit", new { afterSeq, limit });
        return rows.Select(r => new OutboxEvent(r.Seq, r.CommitSeq, DateTime.SpecifyKind(r.Time, DateTimeKind.Utc), r.EventType,
            r.AuthorKind, r.AuthorId, r.CauseId, r.CascadeDepth, JsonDocument.Parse(r.Payload).RootElement.Clone())).ToList();
    }

    /// <summary>События всех ChangeSet с commit_seq больше заданного, по порядку outbox (курсор consumer — commit_seq, раздел 11).</summary>
    public async Task<IReadOnlyList<OutboxEvent>> ReadEventsAfterCommitAsync(long afterCommitSeq, int limit = 10000)
    {
        await using var c = await ds.OpenConnectionAsync();
        var rows = await c.QueryAsync<EventRow>(
            @"SELECT seq AS Seq, commit_seq AS CommitSeq, time AS Time, event_type AS EventType, author_kind AS AuthorKind,
                     author_id AS AuthorId, cause_id AS CauseId, cascade_depth AS CascadeDepth, payload::text AS Payload
              FROM outbox WHERE commit_seq > @afterCommitSeq ORDER BY seq LIMIT @limit", new { afterCommitSeq, limit });
        return rows.Select(r => new OutboxEvent(r.Seq, r.CommitSeq, DateTime.SpecifyKind(r.Time, DateTimeKind.Utc), r.EventType,
            r.AuthorKind, r.AuthorId, r.CauseId, r.CascadeDepth, JsonDocument.Parse(r.Payload).RootElement.Clone())).ToList();
    }

    /// <summary>Все события одного ChangeSet (нужно, когда ChangeSet не уместился в лимит чтения).</summary>
    public async Task<IReadOnlyList<OutboxEvent>> ReadEventsOfCommitAsync(long commitSeq)
    {
        await using var c = await ds.OpenConnectionAsync();
        var rows = await c.QueryAsync<EventRow>(
            @"SELECT seq AS Seq, commit_seq AS CommitSeq, time AS Time, event_type AS EventType, author_kind AS AuthorKind,
                     author_id AS AuthorId, cause_id AS CauseId, cascade_depth AS CascadeDepth, payload::text AS Payload
              FROM outbox WHERE commit_seq = @commitSeq ORDER BY seq", new { commitSeq });
        return rows.Select(r => new OutboxEvent(r.Seq, r.CommitSeq, DateTime.SpecifyKind(r.Time, DateTimeKind.Utc), r.EventType,
            r.AuthorKind, r.AuthorId, r.CauseId, r.CascadeDepth, JsonDocument.Parse(r.Payload).RootElement.Clone())).ToList();
    }

    private sealed record EventRow(long Seq, long CommitSeq, DateTime Time, string EventType, string AuthorKind,
        string AuthorId, Guid? CauseId, int CascadeDepth, string Payload);

    public async Task<CommitInfo?> GetCommitAsync(long commitSeq)
    {
        await using var c = await ds.OpenConnectionAsync();
        var r = await c.QuerySingleOrDefaultAsync<CommitRow>(
            @"SELECT changeset_id AS ChangeSetId, commit_seq AS CommitSeq, commit_time AS Time, author_kind AS AuthorKind,
                     author_id AS AuthorId, cause_id AS CauseId FROM applied_changesets WHERE commit_seq = @commitSeq", new { commitSeq });
        if (r is null) return null;
        var depth = await c.ExecuteScalarAsync<int?>("SELECT max(cascade_depth) FROM outbox WHERE commit_seq = @commitSeq", new { commitSeq }) ?? 0;
        return new CommitInfo(r.CommitSeq, r.ChangeSetId, DateTime.SpecifyKind(r.Time, DateTimeKind.Utc), r.AuthorKind, r.AuthorId, r.CauseId, depth);
    }

    private sealed record CommitRow(Guid ChangeSetId, long CommitSeq, DateTime Time, string AuthorKind, string AuthorId, Guid? CauseId);

    // ---- история атрибута (раздел 8: /elements/{id}/attributes/{name})
    public async Task<IReadOnlyList<(Value Value, DateTime Time)>> GetAttributeHistoryAsync(string elementId, string name)
    {
        await using var c = await ds.OpenConnectionAsync();
        var rows = await c.QueryAsync<(string type, string? value, DateTime time)>(
            @"SELECT tm.type, tm.value, tm.time FROM nodes n JOIN attributes a ON a.nodeid = n.nodeid
              JOIN temporal_mutables tm ON tm.attrid = a.attrid WHERE n.id = @elementId AND a.name = @name
              ORDER BY tm.time, tm.tmid", new { elementId, name });
        return rows.Select(r => (new Value(r.type, r.value), DateTime.SpecifyKind(r.time, DateTimeKind.Utc))).ToList();
    }

    private sealed class PgSnapshot(NpgsqlDataSource ds, DateTime? time) : IGraphSnapshot
    {
        // null → «навсегда»: видны все записи
        private const string StatusOf =
            "(SELECT ti.immstatus FROM temporal_immutables ti WHERE ti.{0} = {1} AND ti.time <= @asof ORDER BY ti.time DESC, ti.tiid DESC LIMIT 1)";
        private static string NodeStatus(string n) => string.Format(StatusOf, "nodeid", n);
        private static string LinkStatus(string l) => string.Format(StatusOf, "linkid", l);

        private DynamicParameters Params(params (string, object?)[] extra)
        {
            var p = new DynamicParameters();
            p.Add("asof", time ?? new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc));
            foreach (var (k, v) in extra) p.Add(k, v);
            return p;
        }

        private sealed record NodeRow(long NodeId, string Id, int NodeType, int? Status);
        private sealed record AttrRow(long NodeId, string Name, bool System, string Type, string? Value);

        private async Task<IReadOnlyList<ElementInfo>> LoadAsync(string[]? ids)
        {
            await using var c = await ds.OpenConnectionAsync();
            var filter = ids is null ? "" : "AND n.id = ANY(@ids)";
            var nodes = (await c.QueryAsync<NodeRow>(
                $@"SELECT n.nodeid AS NodeId, n.id AS Id, n.nodetype AS NodeType, {NodeStatus("n.nodeid")} AS Status
                   FROM nodes n WHERE true {filter} ORDER BY n.nodeid", Params(("ids", ids)))).Where(n => n.Status is not null).ToList();
            if (nodes.Count == 0) return [];
            var nodeIds = nodes.Select(n => n.NodeId).ToArray();
            var attrFilter = ids is null ? "" : "AND a.nodeid = ANY(@nids)";
            var attrs = await c.QueryAsync<AttrRow>(
                $@"SELECT a.nodeid AS NodeId, a.name AS Name, a.system AS System, tm.type AS Type, tm.value AS Value
                   FROM attributes a JOIN LATERAL (SELECT type, value FROM temporal_mutables
                        WHERE attrid = a.attrid AND time <= @asof ORDER BY time DESC, tmid DESC LIMIT 1) tm ON true
                   WHERE tm.value IS NOT NULL {attrFilter}", Params(("nids", nodeIds)));
            var byNode = attrs.GroupBy(a => a.NodeId).ToDictionary(g => g.Key, g => g.ToList());
            return nodes.Select(n =>
            {
                var rows = byNode.GetValueOrDefault(n.NodeId) ?? [];
                return new ElementInfo(n.Id, NodeTypes.Name(n.NodeType), n.Status is 0 or 2,
                    rows.ToDictionary(r => r.Name, r => new Value(r.Type, r.Value)),
                    rows.Where(r => r.System).Select(r => r.Name).ToHashSet());
            }).ToList();
        }

        public async Task<ElementInfo?> GetElementAsync(string id) => (await LoadAsync([id])).FirstOrDefault();
        public Task<IReadOnlyList<ElementInfo>> GetElementsAsync(IReadOnlyCollection<string> ids) => ids.Count == 0
            ? Task.FromResult<IReadOnlyList<ElementInfo>>([]) : LoadAsync(ids.ToArray());
        public Task<IReadOnlyList<ElementInfo>> ListElementsAsync() => LoadAsync(null);

        public async Task<IReadOnlyList<EdgeInfo>> GetEdgesOfAsync(string nodeId)
        {
            await using var c = await ds.OpenConnectionAsync();
            return (await c.QueryAsync<EdgeInfo>(
                $@"SELECT e.id AS EdgeId, s.id AS SourceId, t.id AS TargetId
                   FROM nodes v
                   JOIN linkpoints lv ON lv.nodeid2 = v.nodeid AND lv.linktype IN (1, 2)
                   JOIN nodes e ON e.nodeid = lv.nodeid1 AND e.nodetype = 1
                   JOIN linkpoints ls ON ls.nodeid1 = e.nodeid AND ls.linktype = 1
                   JOIN linkpoints lt ON lt.nodeid1 = e.nodeid AND lt.linktype = 2
                   JOIN nodes s ON s.nodeid = ls.nodeid2
                   JOIN nodes t ON t.nodeid = lt.nodeid2
                   WHERE v.id = @nodeId
                     AND COALESCE({NodeStatus("e.nodeid")} IN (0, 2), false)
                     AND COALESCE({LinkStatus("ls.linkid")} IN (0, 2), false)
                     AND COALESCE({LinkStatus("lt.linkid")} IN (0, 2), false)
                   GROUP BY e.id, s.id, t.id", Params(("nodeId", nodeId)))).ToList();
        }

        private const string EdgeSelect = @"SELECT e.id AS EdgeId, s.id AS SourceId, t.id AS TargetId
                   FROM nodes e
                   JOIN linkpoints ls ON ls.nodeid1 = e.nodeid AND ls.linktype = 1
                   JOIN linkpoints lt ON lt.nodeid1 = e.nodeid AND lt.linktype = 2
                   JOIN nodes s ON s.nodeid = ls.nodeid2
                   JOIN nodes t ON t.nodeid = lt.nodeid2";

        public async Task<EdgeInfo?> GetEdgeAsync(string edgeId)
        {
            await using var c = await ds.OpenConnectionAsync();
            return await c.QueryFirstOrDefaultAsync<EdgeInfo>(
                $@"{EdgeSelect} WHERE e.id = @edgeId AND e.nodetype = 1 AND {NodeStatus("e.nodeid")} IS NOT NULL", Params(("edgeId", edgeId)));
        }

        public async Task<IReadOnlyList<EdgeInfo>> ListEdgesAsync(bool includeDisabled = false)
        {
            await using var c = await ds.OpenConnectionAsync();
            var node = includeDisabled ? $"{NodeStatus("e.nodeid")} IS NOT NULL" : $"COALESCE({NodeStatus("e.nodeid")} IN (0, 2), false)";
            return (await c.QueryAsync<EdgeInfo>(
                $@"{EdgeSelect} WHERE e.nodetype = 1
                     AND {node}
                     AND COALESCE({LinkStatus("ls.linkid")} IN (0, 2), false)
                     AND COALESCE({LinkStatus("lt.linkid")} IN (0, 2), false)", Params())).ToList();
        }

        public async Task<IReadOnlyList<(string Parent, string Child)>> ListInclusionsAsync(bool includeDisabled = false)
        {
            await using var c = await ds.OpenConnectionAsync();
            var nodes = includeDisabled ? "" :
                $"AND COALESCE({NodeStatus("p.nodeid")} IN (0, 2), false) AND COALESCE({NodeStatus("ch.nodeid")} IN (0, 2), false)";
            return (await c.QueryAsync<(string, string)>(
                $@"SELECT p.id, ch.id FROM linkpoints lp JOIN nodes p ON p.nodeid = lp.nodeid1 JOIN nodes ch ON ch.nodeid = lp.nodeid2
                   WHERE lp.linktype IN (0, 3) AND COALESCE({LinkStatus("lp.linkid")} IN (0, 2), false) {nodes}", Params())).ToList();
        }

        private async Task<IReadOnlyList<string>> NeighborsAsync(string id, bool down)
        {
            var (from, to) = down ? ("nodeid1", "nodeid2") : ("nodeid2", "nodeid1");
            await using var c = await ds.OpenConnectionAsync();
            return (await c.QueryAsync<string>(
                $@"SELECT o.id FROM nodes me JOIN linkpoints lp ON lp.{from} = me.nodeid AND lp.linktype IN (0, 3)
                   JOIN nodes o ON o.nodeid = lp.{to}
                   WHERE me.id = @id AND COALESCE({LinkStatus("lp.linkid")} IN (0, 2), false)
                     AND COALESCE({NodeStatus("o.nodeid")} IN (0, 2), false)", Params(("id", id)))).ToList();
        }

        public Task<IReadOnlyList<string>> GetChildrenAsync(string id) => NeighborsAsync(id, true);
        public Task<IReadOnlyList<string>> GetParentsAsync(string id) => NeighborsAsync(id, false);

        public async Task<IReadOnlyList<ElementInfo>> FindByAttrAsync(string name, Value value)
        {
            await using var c = await ds.OpenConnectionAsync();
            var ids = (await c.QueryAsync<string>(
                @"SELECT n.id FROM attributes a JOIN nodes n ON n.nodeid = a.nodeid
                  JOIN LATERAL (SELECT type, value FROM temporal_mutables WHERE attrid = a.attrid AND time <= @asof
                                ORDER BY time DESC, tmid DESC LIMIT 1) tm ON true
                  WHERE a.name = @name AND tm.type = @type AND tm.value = @text",
                Params(("name", name), ("type", value.Type), ("text", value.Text)))).ToArray();
            return (await GetElementsAsync(ids)).Where(e => e.Active).ToList();
        }
    }
}
