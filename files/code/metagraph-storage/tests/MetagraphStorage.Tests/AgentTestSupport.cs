using MetagraphAgents;
using MetagraphStorage;

namespace MetagraphStorage.Tests;

/// <summary>Общее окружение тестов среды агентов: писатель, читатель, движок и помощники для данных.</summary>
public sealed class AgentEnv : IAsyncDisposable
{
    public StorageWriter Writer = null!;
    public MetagraphReader Reader = null!;
    public RuleEngine Engine = null!;
    public readonly PostgresFixture Pg;
    public static readonly Author Me = Author.User("tester");

    public AgentEnv(PostgresFixture pg) => Pg = pg;

    public static async Task<AgentEnv> StartAsync(PostgresFixture pg, RuleEngineOptions? opt = null)
    {
        await pg.ResetAsync();
        var e = new AgentEnv(pg);
        e.Writer = new StorageWriter(pg.ConnectionString);
        await e.Writer.StartAsync();
        e.Reader = new MetagraphReader(pg.DataSource);
        e.Engine = new RuleEngine(pg.DataSource, e.Writer, opt);
        return e;
    }

    public RuleEngine NewEngine(RuleEngineOptions? opt = null) => new(Pg.DataSource, Writer, opt);

    public async Task<CommitResult> Commit(params Operation[] ops) => await Writer.SubmitAsync(new ChangeSet { Author = Me, Ops = ops.ToList() });

    public async Task<string> Create(string type, Dictionary<string, Value> attrs)
    {
        var r = await Commit(new CreateElement { Alias = "$x", Attrs = attrs, SystemAttrs = { ["type_name"] = type } });
        return r.Created["$x"];
    }

    public Task<string> Student(string name, int course) => Create("Student", new() { ["name"] = name, ["course"] = course });
    public Task<string> Group(string name) => Create("Group", new() { ["name"] = name });

    public async Task<string> Edge(string from, string to, string? label = null)
    {
        var attrs = new Dictionary<string, Value>();
        if (label is not null) attrs["label"] = label;
        return (await Commit(new CreateEdge { Source = from, Target = to, Attrs = attrs, Alias = "$e" })).Created["$e"];
    }

    public async Task<List<ElementInfo>> ActiveOfType(string type) =>
        (await (await Reader.SnapshotAsync()).ListElementsAsync()).Where(e => e.Active && e.Kind == "vertex" && e.Get("type_name")?.Text == type).ToList();

    public async ValueTask DisposeAsync() => await Writer.DisposeAsync();

    public const string CardAgent = """
    { "name": "Карточки", "rules": [ {
      "name": "Карточка студента", "salience": 0,
      "pattern": {
        "nodes": [ { "var": "?s", "type_name": "Student", "where": [["course", ">=", 2]] }, { "var": "?g", "type_name": "Group" } ],
        "links": [ { "var": "?e", "kind": "edge", "from": "?s", "to": "?g", "where": [["label", "=", "учится в"]] } ],
        "join": [],
        "not": [ { "nodes": [ { "var": "?k", "type_name": "Карточка" } ], "links": [ { "kind": "edge", "from": "?k", "to": "?s" } ] } ]
      },
      "ops": [
        { "op": "create_element", "type_name": "Карточка", "as": "?c", "attrs": { "name": "?s.name", "group": "?g.name" } },
        { "op": "create_edge", "from": "?c", "to": "?s" },
        { "op": "create_edge", "from": "?c", "to": "?g" }
      ] } ] }
    """;
}
