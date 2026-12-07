using System.Text.Json;
using Dapper;
using Npgsql;

namespace MetagraphStorage;

internal sealed record NodeRef(long NodeId, string Id, int NodeType);

public static class NodeTypes
{
    public const int Vertex = 0, Edge = 1, Metaedge = 2;
    public static string Name(int t) => t switch { 0 => "vertex", 1 => "edge", 2 => "metaedge", _ => "?" };
}

/// <summary>Связи таблицы II статьи.</summary>
public static class LinkTypes
{
    public const int IncludeInMetavertex = 0, EdgeSource = 1, EdgeTarget = 2,
        IncludeInMetaedge = 3, MetaedgeSource = 4, MetaedgeTarget = 5;
}

/// <summary>Время фиксации: clock_timestamp() со строгим ростом, не меньше предыдущего + 1 мкс (7.2).</summary>
public sealed class MonotonicClock(DateTime? floor = null)
{
    private DateTime? _last = floor;

    public async Task<DateTime> NextAsync(NpgsqlConnection conn, NpgsqlTransaction? tx = null)
    {
        var now = DateTime.SpecifyKind(await conn.ExecuteScalarAsync<DateTime>("SELECT clock_timestamp()", transaction: tx), DateTimeKind.Utc);
        if (_last is { } l && now <= l) now = l.AddTicks(10); // 10 тиков = 1 мкс
        _last = now;
        return now;
    }

    public static async Task<MonotonicClock> LoadAsync(NpgsqlConnection conn)
    {
        var floor = await conn.ExecuteScalarAsync<DateTime?>("SELECT max(commit_time) FROM applied_changesets");
        return new MonotonicClock(floor is null ? null : DateTime.SpecifyKind(floor.Value, DateTimeKind.Utc));
    }
}

/// <summary>
/// Применение ChangeSet одной транзакцией (раздел 7). Вызывается единственным писателем, поэтому
/// проверки предусловий и циклов не требуют блокировок строк.
/// </summary>
public static class ChangeSetApplier
{
    internal const string NodeActiveSql =
        "(SELECT ti.immstatus FROM temporal_immutables ti WHERE ti.nodeid = {0} ORDER BY ti.time DESC, ti.tiid DESC LIMIT 1) IN (0, 2)";
    internal const string LinkActiveSql =
        "(SELECT ti.immstatus FROM temporal_immutables ti WHERE ti.linkid = {0} ORDER BY ti.time DESC, ti.tiid DESC LIMIT 1) IN (0, 2)";

    /// <param name="conn">Соединение в состоянии Open; транзакцию открываем здесь.</param>
    public static async Task<CommitResult> ApplyAsync(NpgsqlConnection conn, ChangeSet cs, MonotonicClock clock,
        int maxOps = ChangeSet.MaxOpsDefault)
    {
        cs.Validate(maxOps);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var dup = await conn.QuerySingleOrDefaultAsync<(long commit_seq, DateTime commit_time, string created)?>(
                "SELECT commit_seq, commit_time, created::text AS created FROM applied_changesets WHERE changeset_id = @id",
                new { id = cs.ChangeSetId }, tx);
            if (dup is { } d)
            {
                await tx.RollbackAsync();
                return new CommitResult(cs.ChangeSetId, d.commit_seq, DateTime.SpecifyKind(d.commit_time, DateTimeKind.Utc), true,
                    JsonSerializer.Deserialize<Dictionary<string, string>>(d.created)!);
            }
            var t = await clock.NextAsync(conn, tx);
            var run = new Run(conn, tx, cs, t);
            await run.ExecuteAsync();
            var result = await run.FinishAsync();
            await tx.CommitAsync();
            return result;
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    private sealed class Run(NpgsqlConnection conn, NpgsqlTransaction tx, ChangeSet cs, DateTime t)
    {
        private readonly Dictionary<string, NodeRef> _aliases = new();
        private readonly List<(string Type, object Payload)> _events = new();
        private int _i = -1;

        private InvalidChangeSetException Bad(string msg) => new(msg, _i >= 0 ? _i : null);

        public async Task ExecuteAsync()
        {
            foreach (var pre in cs.Preconditions) await CheckPreconditionAsync(pre);
            for (_i = 0; _i < cs.Ops.Count; _i++)
            {
                switch (cs.Ops[_i])
                {
                    case CreateElement o: await AddNodeAsync(NodeTypes.Vertex, o.Id, o.Alias, o.Attrs, o.SystemAttrs); break;
                    case CreateEdge o: await CreateEdgeAsync(o); break;
                    case Include o: await IncludeAsync(o); break;
                    case SetAttr o: await WriteAttrAsync(await ActiveAsync(o.Element, "элемент"), o.Name, o.Value, o.System); break;
                    case Disable o: await ToggleAsync(o.Element, disable: true); break;
                    case Restore o: await ToggleAsync(o.Element, disable: false); break;
                    default: throw Bad($"неизвестная операция: {cs.Ops[_i].GetType().Name}");
                }
            }
        }

        public async Task<CommitResult> FinishAsync()
        {
            var seq = await conn.ExecuteScalarAsync<long>("SELECT nextval('commit_seq_seq')", transaction: tx);
            var created = _aliases.ToDictionary(a => a.Key, a => a.Value.Id);
            await conn.ExecuteAsync(
                @"INSERT INTO applied_changesets(changeset_id, commit_seq, commit_time, author_kind, author_id, session_id,
                      cause_id, source, reason, op_count, created)
                  VALUES (@id, @seq, @t, @ak, @aid, @sess, @cause, @src, @reason, @n, @created::jsonb)",
                new
                {
                    id = cs.ChangeSetId, seq, t, ak = cs.Author.KindName, aid = cs.Author.Id, sess = cs.SessionId,
                    cause = cs.CauseId, src = cs.Source, reason = cs.Reason, n = cs.Ops.Count,
                    created = JsonSerializer.Serialize(created),
                }, tx);
            _events.Add(("ChangeSetCommitted", new { changeset_id = cs.ChangeSetId, op_count = cs.Ops.Count }));
            foreach (var (type, payload) in _events)
                await conn.ExecuteAsync(
                    @"INSERT INTO outbox(commit_seq, time, event_type, author_kind, author_id, cause_id, cascade_depth, payload)
                      VALUES (@seq, @t, @type, @ak, @aid, @cause, @depth, @payload::jsonb)",
                    new
                    {
                        seq, t, type, ak = cs.Author.KindName, aid = cs.Author.Id, cause = cs.CauseId,
                        depth = cs.CascadeDepth, payload = JsonSerializer.Serialize(payload),
                    }, tx);
            await conn.ExecuteAsync("SELECT pg_notify('mg_outbox', @s)", new { s = seq.ToString() }, tx); // будит consumer (11)
            return new CommitResult(cs.ChangeSetId, seq, t, false, created);
        }

        // ---------------------------------------------------------------- ссылки
        private async Task<NodeRef> ResolveAsync(string r)
        {
            if (r.StartsWith('$'))
                return _aliases.TryGetValue(r, out var a) ? a : throw Bad($"неизвестный псевдоним {r}");
            var n = await conn.QuerySingleOrDefaultAsync<NodeRef>(
                "SELECT nodeid AS NodeId, id AS Id, nodetype AS NodeType FROM nodes WHERE id = @r", new { r }, tx);
            return n ?? throw Bad($"элемент не найден: {r}");
        }

        private Task<bool> IsActiveAsync(long nodeId) =>
            conn.ExecuteScalarAsync<bool>("SELECT COALESCE(" + string.Format(NodeActiveSql, "@n") + ", false)", new { n = nodeId }, tx);

        private async Task<NodeRef> ActiveAsync(string r, string what)
        {
            var n = await ResolveAsync(r);
            return await IsActiveAsync(n.NodeId) ? n : throw Bad($"{what} отключён: {n.Id}");
        }

        private async Task<NodeRef> EndpointAsync(string r, string what)
        {
            var n = await ActiveAsync(r, what);
            return n.NodeType == NodeTypes.Vertex ? n
                : throw Bad($"{what} должен быть вершиной/метавершиной, а не {NodeTypes.Name(n.NodeType)}: {n.Id}");
        }

        // ---------------------------------------------------------------- предусловия
        private async Task CheckPreconditionAsync(Precondition pre)
        {
            switch (pre)
            {
                case Exists e:
                {
                    var n = await PreNodeAsync(e.Element);
                    if (!await IsActiveAsync(n.NodeId)) throw new PreconditionFailedException($"предусловие: элемент отключён: {e.Element}");
                    break;
                }
                case AttrEquals a:
                {
                    a.Value.Validate();
                    var n = await PreNodeAsync(a.Element);
                    var have = await CurrentAttrAsync(n.NodeId, a.Name);
                    var haveN = have is null || have.IsNull ? null : have;
                    var wantN = a.Value.IsNull ? null : a.Value;
                    if (haveN != wantN)
                        throw new PreconditionFailedException($"предусловие: {a.Element}.{a.Name} = {haveN?.ToString() ?? "null"}, ожидалось {wantN?.ToString() ?? "null"}");
                    break;
                }
                default: throw new InvalidChangeSetException($"неизвестное предусловие: {pre.GetType().Name}");
            }
        }

        private async Task<NodeRef> PreNodeAsync(string r) =>
            (r.StartsWith('$') ? null : await conn.QuerySingleOrDefaultAsync<NodeRef>(
                "SELECT nodeid AS NodeId, id AS Id, nodetype AS NodeType FROM nodes WHERE id = @r", new { r }, tx))
            ?? throw new PreconditionFailedException($"предусловие: элемент не найден: {r}");

        // ---------------------------------------------------------------- атрибуты
        private async Task<Value?> CurrentAttrAsync(long nodeId, string name)
        {
            var row = await conn.QuerySingleOrDefaultAsync<(string type, string? value)?>(
                @"SELECT tm.type, tm.value FROM attributes a
                  JOIN LATERAL (SELECT type, value FROM temporal_mutables WHERE attrid = a.attrid
                                ORDER BY time DESC, tmid DESC LIMIT 1) tm ON true
                  WHERE a.nodeid = @n AND a.name = @name", new { n = nodeId, name }, tx);
            return row is { } r ? new Value(r.type, r.value) : null;
        }

        private async Task WriteAttrAsync(NodeRef node, string name, Value value, bool system)
        {
            if (string.IsNullOrEmpty(name)) throw Bad("имя атрибута должно быть непустым");
            value.Validate();
            if (value.Type == "ref" && value.Text is not null)
                value = Value.Ref((await ResolveAsync(value.Text)).Id); // $alias -> id, проверка существования
            var row = await conn.QuerySingleOrDefaultAsync<(long attrid, bool system)?>(
                "SELECT attrid, system FROM attributes WHERE nodeid = @n AND name = @name", new { n = node.NodeId, name }, tx);
            long attrId;
            Value? old = null;
            if (row is null)
                attrId = await conn.ExecuteScalarAsync<long>(
                    "INSERT INTO attributes(nodeid, id, system, name) VALUES (@n, @id, @system, @name) RETURNING attrid",
                    new { n = node.NodeId, id = node.Id, system, name }, tx);
            else
            {
                attrId = row.Value.attrid;
                if (row.Value.system != system) throw Bad($"атрибут {name} у {node.Id} уже существует с system={row.Value.system}");
                old = await CurrentAttrAsync(node.NodeId, name);
                if (old == value) return; // без изменений: не пишем, события нет
            }
            await conn.ExecuteAsync("INSERT INTO temporal_mutables(attrid, type, value, time) VALUES (@attrId, @type, @value, @t)",
                new { attrId, type = value.Type, value = value.Text, t }, tx);
            _events.Add(("AttributeChanged", new { element = node.Id, name, system, old, @new = value }));
        }

        private async Task WriteAttrsAsync(NodeRef node, Dictionary<string, Value> attrs, bool system)
        {
            foreach (var (k, v) in attrs) await WriteAttrAsync(node, k, v, system);
        }

        // ---------------------------------------------------------------- узлы и связи
        private async Task<NodeRef> AddNodeAsync(int nodeType, string? wantedId, string? alias,
            Dictionary<string, Value> attrs, Dictionary<string, Value> systemAttrs, bool? directed = null)
        {
            if (alias is not null)
            {
                if (alias.Length < 2 || alias[0] != '$') throw Bad($"псевдоним должен начинаться с '$': {alias}");
                if (_aliases.ContainsKey(alias)) throw Bad($"псевдоним {alias} уже использован");
            }
            string id;
            if (wantedId is null) id = Guid.NewGuid().ToString();
            else
            {
                if (!Guid.TryParse(wantedId, out var g)) throw Bad($"id должен быть UUID: {wantedId}");
                id = g.ToString();
                if (await conn.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM nodes WHERE id = @id)", new { id }, tx))
                    throw Bad($"элемент с id {id} уже существует");
            }
            var nodeId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO nodes(id, nodetype) VALUES (@id, @nodeType) RETURNING nodeid", new { id, nodeType }, tx);
            await conn.ExecuteAsync("INSERT INTO temporal_immutables(nodeid, immstatus, time) VALUES (@nodeId, 0, @t)", new { nodeId, t }, tx);
            var node = new NodeRef(nodeId, id, nodeType);
            if (alias is not null) _aliases[alias] = node;
            _events.Add(("ElementAdded", new { id, kind = NodeTypes.Name(nodeType) }));
            if (directed is { } dir) await WriteAttrAsync(node, "directed", Value.Bool(dir), true);
            await WriteAttrsAsync(node, systemAttrs, true);
            await WriteAttrsAsync(node, attrs, false);
            return node;
        }

        private async Task AddLinkAsync(NodeRef n1, NodeRef n2, int linkType)
        {
            var linkId = await conn.ExecuteScalarAsync<long>(
                @"INSERT INTO linkpoints(nodeid1, nodeid2, id1, id2, linktype) VALUES (@a, @b, @ia, @ib, @lt) RETURNING linkid",
                new { a = n1.NodeId, b = n2.NodeId, ia = n1.Id, ib = n2.Id, lt = linkType }, tx);
            await conn.ExecuteAsync("INSERT INTO temporal_immutables(linkid, immstatus, time) VALUES (@linkId, 0, @t)", new { linkId, t }, tx);
            _events.Add(("LinkAdded", new { id1 = n1.Id, id2 = n2.Id, linktype = linkType }));
        }

        private async Task CreateEdgeAsync(CreateEdge o)
        {
            var src = await EndpointAsync(o.Source, "начало ребра");
            var dst = await EndpointAsync(o.Target, "конец ребра");
            var edge = await AddNodeAsync(NodeTypes.Edge, o.Id, o.Alias, o.Attrs, o.SystemAttrs, o.Directed);
            await AddLinkAsync(edge, src, LinkTypes.EdgeSource);
            await AddLinkAsync(edge, dst, LinkTypes.EdgeTarget);
        }

        private async Task<bool> WouldCycleAsync(NodeRef parent, NodeRef child)
        {
            if (parent.NodeId == child.NodeId) return true;
            // Идём вверх по активным связям вложения от parent; если встретили child — цикл.
            return await conn.ExecuteScalarAsync<bool>(
                @"WITH RECURSIVE anc(nodeid) AS (
                      SELECT @p::bigint
                      UNION
                      SELECT lp.nodeid1 FROM linkpoints lp JOIN anc ON lp.nodeid2 = anc.nodeid
                       WHERE lp.linktype IN (0, 3) AND COALESCE(" + string.Format(LinkActiveSql, "lp.linkid") + @", false))
                  SELECT EXISTS(SELECT 1 FROM anc WHERE nodeid = @c)",
                new { p = parent.NodeId, c = child.NodeId }, tx);
        }

        private async Task IncludeAsync(Include o)
        {
            var parent = await ActiveAsync(o.Parent, "контейнер");
            var child = await ActiveAsync(o.Child, "вкладываемый элемент");
            if (parent.NodeType != NodeTypes.Vertex)
                throw Bad($"вкладывать можно только в вершину/метавершину: {parent.Id}");
            if (await WouldCycleAsync(parent, child))
                throw Bad($"цикл вложенности: {child.Id} уже содержит {parent.Id} (или это один элемент)");
            if (await conn.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS(SELECT 1 FROM linkpoints WHERE nodeid1 = @a AND nodeid2 = @b AND linktype = 0)",
                    new { a = parent.NodeId, b = child.NodeId }, tx))
                throw Bad($"{child.Id} уже вложен в {parent.Id} (или вложение отключено)");
            await AddLinkAsync(parent, child, LinkTypes.IncludeInMetavertex);
        }

        private async Task ToggleAsync(string element, bool disable)
        {
            var n = await ResolveAsync(element);
            var active = await IsActiveAsync(n.NodeId);
            if (disable && !active) throw Bad($"элемент уже отключён: {n.Id}");
            if (!disable && active) throw Bad($"элемент не отключён: {n.Id}");
            await conn.ExecuteAsync("INSERT INTO temporal_immutables(nodeid, immstatus, time) VALUES (@nid, @st, @t)",
                new { nid = n.NodeId, st = disable ? 1 : 2, t }, tx);
            _events.Add((disable ? "ElementDisabled" : "ElementRestored", new { id = n.Id, kind = NodeTypes.Name(n.NodeType) }));
        }
    }
}
