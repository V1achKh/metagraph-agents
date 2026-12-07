using Dapper;
using MetagraphStorage;
using Npgsql;

namespace MetagraphStorage.Tests;

[Collection("pg")]
public sealed class StorageTests : IAsyncLifetime
{
    private readonly PostgresFixture _pg;
    private StorageWriter _w = null!;
    private MetagraphReader _r = null!;
    private static readonly Author Me = Author.User("tester");

    public StorageTests(PostgresFixture pg) => _pg = pg;

    public async Task InitializeAsync()
    {
        await _pg.ResetAsync();
        _w = new StorageWriter(_pg.ConnectionString);
        await _w.StartAsync();
        _r = new MetagraphReader(_pg.DataSource);
    }

    public async Task DisposeAsync() => await _w.DisposeAsync();

    private Task<CommitResult> Commit(params Operation[] ops) =>
        _w.SubmitAsync(new ChangeSet { Author = Me, Ops = ops.ToList() });

    private async Task<string> Vertex(string name, string alias = "$v")
    {
        var r = await Commit(new CreateElement { Alias = alias, Attrs = { ["name"] = name } });
        return r.Created[alias];
    }

    [Fact]
    public async Task Create_vertex_with_attributes_and_read_back()
    {
        var r = await Commit(new CreateElement
        {
            Alias = "$s", Attrs = { ["name"] = "Иван", ["course"] = 2, ["gpa"] = 4.5, ["active"] = true },
            SystemAttrs = { ["kind"] = "demo" },
        });
        var snap = await _r.SnapshotAsync();
        var e = await snap.GetElementAsync(r.Created["$s"]);
        Assert.NotNull(e);
        Assert.Equal("vertex", e.Kind);
        Assert.True(e.Active);
        Assert.Equal(Value.Int(2), e.Get("course"));
        Assert.Equal(4.5, e.Get("gpa")!.ToObject());
        Assert.Contains("kind", e.SystemAttrs);
        Assert.DoesNotContain("name", e.SystemAttrs);
        Assert.Equal(1, r.CommitSeq);
    }

    [Fact]
    public async Task Edge_connects_two_vertices_and_is_listed_for_both_endpoints()
    {
        var a = await Vertex("a", "$a");
        var b = await Vertex("b", "$b");
        var r = await Commit(new CreateEdge { Source = a, Target = b, Alias = "$e", Attrs = { ["label"] = "учится в" } });
        var snap = await _r.SnapshotAsync();
        var fromA = await snap.GetEdgesOfAsync(a);
        var fromB = await snap.GetEdgesOfAsync(b);
        Assert.Equal(new EdgeInfo(r.Created["$e"], a, b), Assert.Single(fromA));
        Assert.Equal(Assert.Single(fromA), Assert.Single(fromB));
        Assert.Equal("edge", (await snap.GetElementAsync(r.Created["$e"]))!.Kind);
    }

    [Fact]
    public async Task Edge_endpoint_must_be_an_active_vertex()
    {
        var a = await Vertex("a", "$a");
        var b = await Vertex("b", "$b");
        var e = (await Commit(new CreateEdge { Source = a, Target = b, Alias = "$e" })).Created["$e"];
        await Assert.ThrowsAsync<InvalidChangeSetException>(() => Commit(new CreateEdge { Source = e, Target = b }));
        await Commit(new Disable { Element = b });
        await Assert.ThrowsAsync<InvalidChangeSetException>(() => Commit(new CreateEdge { Source = a, Target = b }));
    }

    [Fact]
    public async Task Include_builds_hierarchy_and_vertex_becomes_metavertex()
    {
        var mv = await Vertex("mv", "$m");
        var child = await Vertex("c", "$c");
        await Commit(new Include { Parent = mv, Child = child });
        var snap = await _r.SnapshotAsync();
        Assert.Equal([child], await snap.GetChildrenAsync(mv));
        Assert.Equal([mv], await snap.GetParentsAsync(child));
        // холонизм: один элемент входит в несколько метавершин
        var mv2 = await Vertex("mv2", "$m2");
        await Commit(new Include { Parent = mv2, Child = child });
        Assert.Equal(2, (await (await _r.SnapshotAsync()).GetParentsAsync(child)).Count);
    }

    [Fact]
    public async Task Nesting_cycles_are_rejected_and_nothing_is_written()
    {
        var a = await Vertex("a", "$a");
        var b = await Vertex("b", "$b");
        var c = await Vertex("c", "$c");
        await Commit(new Include { Parent = a, Child = b });
        await Commit(new Include { Parent = b, Child = c });
        var before = await _r.MaxCommitSeqAsync();
        var ex = await Assert.ThrowsAsync<InvalidChangeSetException>(() => Commit(new Include { Parent = c, Child = a }));
        Assert.Contains("цикл", ex.Message);
        await Assert.ThrowsAsync<InvalidChangeSetException>(() => Commit(new Include { Parent = a, Child = a }));
        Assert.Equal(before, await _r.MaxCommitSeqAsync());
    }

    [Fact]
    public async Task Changeset_is_atomic_failure_rolls_back_everything()
    {
        var a = await Vertex("a", "$a");
        var cs = new ChangeSet
        {
            Author = Me,
            Ops = [new CreateElement { Alias = "$x", Attrs = { ["name"] = "x" } },
                   new Include { Parent = a, Child = "$x" },
                   new Include { Parent = a, Child = "$x" }], // дубль → отказ
        };
        var ex = await Assert.ThrowsAsync<InvalidChangeSetException>(() => _w.SubmitAsync(cs));
        Assert.Equal(2, ex.OpIndex);
        var snap = await _r.SnapshotAsync();
        Assert.Empty(await snap.GetChildrenAsync(a));
        Assert.Single(await snap.ListElementsAsync()); // остался только a
        await using var c = await _pg.DataSource.OpenConnectionAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM outbox WHERE commit_seq > 1"));
    }

    [Fact]
    public async Task Aliases_let_one_changeset_reference_what_it_creates()
    {
        var r = await Commit(
            new CreateElement { Alias = "$s", Attrs = { ["name"] = "S" } },
            new CreateElement { Alias = "$g", Attrs = { ["name"] = "G" } },
            new CreateEdge { Source = "$s", Target = "$g", Alias = "$e" },
            new SetAttr { Element = "$s", Name = "group", Value = Value.Ref("$g") });
        var snap = await _r.SnapshotAsync();
        var s = (await snap.GetElementAsync(r.Created["$s"]))!;
        Assert.Equal(Value.Ref(r.Created["$g"]), s.Get("group")); // $g заменён на настоящий id
        Assert.Single(await snap.GetEdgesOfAsync(r.Created["$g"]));
    }

    [Fact]
    public async Task Disable_and_restore_keep_history_and_asOf_reads_the_past()
    {
        var a = await Vertex("a", "$a");
        var seqCreated = await _r.MaxCommitSeqAsync();
        await Commit(new SetAttr { Element = a, Name = "name", Value = "a2" });
        var seqRenamed = await _r.MaxCommitSeqAsync();
        await Commit(new Disable { Element = a });
        var seqDisabled = await _r.MaxCommitSeqAsync();
        await Commit(new Restore { Element = a });

        var now = (await (await _r.SnapshotAsync()).GetElementAsync(a))!;
        Assert.True(now.Active);
        Assert.Equal(Value.Str("a2"), now.Get("name"));

        var atCreate = (await (await _r.SnapshotAsync(AsOf.Seq(seqCreated))).GetElementAsync(a))!;
        Assert.Equal(Value.Str("a"), atCreate.Get("name"));
        var atRename = (await (await _r.SnapshotAsync(AsOf.Seq(seqRenamed))).GetElementAsync(a))!;
        Assert.Equal(Value.Str("a2"), atRename.Get("name"));
        var atDisabled = (await (await _r.SnapshotAsync(AsOf.Seq(seqDisabled))).GetElementAsync(a))!;
        Assert.False(atDisabled.Active);

        var hist = await _r.GetAttributeHistoryAsync(a, "name");
        Assert.Equal(["a", "a2"], hist.Select(h => h.Value.Text));
        await using var c = await _pg.DataSource.OpenConnectionAsync();
        Assert.Equal(3, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM temporal_immutables WHERE nodeid IS NOT NULL")); // added, disabled, restored
    }

    [Fact]
    public async Task Element_does_not_exist_before_it_was_added()
    {
        var a = await Vertex("a", "$a");
        var first = await _r.MaxCommitSeqAsync();
        var b = await Vertex("b", "$b");
        var old = await _r.SnapshotAsync(AsOf.Seq(first));
        Assert.NotNull(await old.GetElementAsync(a));
        Assert.Null(await old.GetElementAsync(b));
        Assert.Single(await old.ListElementsAsync());
    }

    [Fact]
    public async Task Disabled_element_does_not_appear_in_navigation()
    {
        var mv = await Vertex("mv", "$m");
        var c1 = await Vertex("c1", "$c1");
        var c2 = await Vertex("c2", "$c2");
        await Commit(new Include { Parent = mv, Child = c1 }, new Include { Parent = mv, Child = c2 });
        await Commit(new Disable { Element = c1 });
        Assert.Equal([c2], await (await _r.SnapshotAsync()).GetChildrenAsync(mv));
        await Commit(new Restore { Element = c1 });
        Assert.Equal(2, (await (await _r.SnapshotAsync()).GetChildrenAsync(mv)).Count);
    }

    [Fact]
    public async Task Writing_the_same_value_is_a_noop_without_event()
    {
        var a = await Vertex("a", "$a");
        await Commit(new SetAttr { Element = a, Name = "name", Value = "a" });
        var events = await _r.ReadEventsAsync(0);
        Assert.DoesNotContain(events.Skip(3), e => e.EventType == "AttributeChanged" && e.CommitSeq == 2);
        Assert.Single(await _r.GetAttributeHistoryAsync(a, "name"));
    }

    [Fact]
    public async Task Preconditions_guard_the_changeset()
    {
        var a = await Vertex("a", "$a");
        await Commit(new SetAttr { Element = a, Name = "n", Value = 1 });
        // значение не то → отказ
        await Assert.ThrowsAsync<PreconditionFailedException>(() => _w.SubmitAsync(new ChangeSet
        {
            Author = Me, Ops = [new SetAttr { Element = a, Name = "n", Value = 2 }],
            Preconditions = [new AttrEquals(a, "n", 99)],
        }));
        // значение то → проходит; «атрибута нет» — Value.Null
        await _w.SubmitAsync(new ChangeSet
        {
            Author = Me, Ops = [new SetAttr { Element = a, Name = "n", Value = 2 }],
            Preconditions = [new AttrEquals(a, "n", 1), new AttrEquals(a, "absent", Value.Null), new Exists(a)],
        });
        await Commit(new Disable { Element = a });
        await Assert.ThrowsAsync<PreconditionFailedException>(() => _w.SubmitAsync(new ChangeSet
        {
            Author = Me, Ops = [new Restore { Element = a }], Preconditions = [new Exists(a)],
        }));
    }

    [Fact]
    public async Task Retry_with_same_changeset_id_is_idempotent()
    {
        var cs = new ChangeSet { Author = Me, Ops = [new CreateElement { Alias = "$x", Attrs = { ["name"] = "x" } }] };
        var first = await _w.SubmitAsync(cs);
        var second = await _w.SubmitAsync(cs); // клиент не получил ответ и повторил
        Assert.False(first.Duplicate);
        Assert.True(second.Duplicate);
        Assert.Equal(first.CommitSeq, second.CommitSeq);
        Assert.Equal(first.Created["$x"], second.Created["$x"]);
        Assert.Single(await (await _r.SnapshotAsync()).ListElementsAsync());
    }

    [Fact]
    public async Task Commit_times_are_strictly_increasing_and_commit_seq_has_no_gaps()
    {
        var tasks = Enumerable.Range(0, 50).Select(i => Commit(new CreateElement { Attrs = { ["i"] = i } })).ToArray();
        var res = await Task.WhenAll(tasks);
        var ordered = res.OrderBy(r => r.CommitSeq).ToList();
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), ordered.Select(r => r.CommitSeq));
        for (var i = 1; i < ordered.Count; i++) Assert.True(ordered[i].CommitTime > ordered[i - 1].CommitTime);
    }

    [Fact]
    public async Task Outbox_events_share_commit_seq_and_carry_provenance()
    {
        var cause = Guid.NewGuid();
        var r = await _w.SubmitAsync(new ChangeSet
        {
            Author = Author.Agent("agent-1"), CauseId = cause, CascadeDepth = 3, SessionId = "s1", Reason = "test",
            Ops = [new CreateElement { Alias = "$a" }, new CreateElement { Alias = "$b" },
                   new CreateEdge { Source = "$a", Target = "$b", Attrs = { ["label"] = "x" } }],
        });
        var ev = await _r.ReadEventsAsync(0);
        Assert.All(ev, e => { Assert.Equal(r.CommitSeq, e.CommitSeq); Assert.Equal("agent-1", e.AuthorId); Assert.Equal(3, e.CascadeDepth); Assert.Equal(cause, e.CauseId); });
        var types = ev.Select(e => e.EventType).OrderBy(x => x).ToList();
        Assert.Equal(["AttributeChanged", "AttributeChanged", "ChangeSetCommitted", "ElementAdded", "ElementAdded", "ElementAdded", "LinkAdded", "LinkAdded"], types);
    }

    [Fact]
    public async Task Second_writer_cannot_start_while_first_holds_the_lock()
    {
        await using var second = new StorageWriter(_pg.ConnectionString);
        await Assert.ThrowsAsync<WriterLockNotAcquiredException>(() => second.StartAsync());
    }

    [Fact]
    public async Task Queue_overflow_is_reported_as_busy()
    {
        await _w.DisposeAsync();
        _w = new StorageWriter(_pg.ConnectionString, new StorageWriterOptions { QueueCapacity = 2 });
        await _w.StartAsync();
        var tasks = new List<Task<CommitResult>>();
        var busy = 0;
        for (var i = 0; i < 200; i++)
        {
            try { tasks.Add(_w.SubmitAsync(new ChangeSet { Author = Me, Ops = [new CreateElement { Attrs = { ["i"] = i } }] })); }
            catch (WriterBusyException) { busy++; }
        }
        await Task.WhenAll(tasks);
        Assert.True(busy > 0);
    }

    [Fact]
    public async Task Writer_reconnects_and_retakes_lock_after_connection_is_killed()
    {
        await Vertex("warmup", "$w");
        await using (var c = await _pg.DataSource.OpenConnectionAsync())
            await c.ExecuteAsync("SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND objid = @k AND pid <> pg_backend_pid()",
                new { k = (int)(StorageWriter.WriterLockKey & 0xFFFFFFFF) });
        // первый запрос после разрыва может получить «повторите»; клиент повторяет с тем же changeset_id
        var cs = new ChangeSet { Author = Me, Ops = [new CreateElement { Alias = "$after" }] };
        CommitResult? res = null;
        for (var i = 0; i < 50 && res is null; i++)
        {
            try { res = await _w.SubmitAsync(cs); }
            catch (WriterUnavailableException) { await Task.Delay(100); }
        }
        Assert.NotNull(res);
        Assert.True(_w.HoldsLock);
    }

    [Fact]
    public async Task Too_many_operations_are_rejected()
    {
        var ops = Enumerable.Range(0, 501).Select(_ => (Operation)new CreateElement()).ToList();
        await Assert.ThrowsAsync<InvalidChangeSetException>(() => _w.SubmitAsync(new ChangeSet { Author = Me, Ops = ops }));
    }

    [Fact]
    public void Changeset_roundtrips_through_json()
    {
        var cs = new ChangeSet
        {
            Author = Author.Agent("a"),
            Ops = [new CreateElement { Alias = "$a", Attrs = { ["n"] = 1, ["s"] = "x" } },
                   new CreateEdge { Source = "$a", Target = "$a", Attrs = { ["l"] = Value.Ref("$a") } },
                   new SetAttr { Element = "$a", Name = "n", Value = 2 }, new Disable { Element = "$a" }],
            Preconditions = [new AttrEquals("x", "n", 1), new Exists("x")],
        };
        var back = ChangeSet.FromJson(cs.ToJson());
        Assert.Equal(cs.Ops.Count, back.Ops.Count);
        Assert.IsType<CreateEdge>(back.Ops[1]);
        Assert.Equal(Value.Int(2), ((SetAttr)back.Ops[2]).Value);
        Assert.Equal(new AttrEquals("x", "n", 1), back.Preconditions[0]);
        Assert.Equal(cs.ChangeSetId, back.ChangeSetId);
    }
}
