using System.Globalization;
using System.Text;
using System.Text.Json;
using MetagraphAgents.CentralApi;
using MetagraphAgents.Rules;
using MetagraphStorage;

Console.OutputEncoding = Encoding.UTF8;
if (args is ["--help"] or ["-h"])
{
    PrintUsage(Console.Out);
    return 0;
}
if (args.Length < 2 || !Uri.TryCreate(args[1], UriKind.Absolute, out var address)
    || address.Scheme is not ("http" or "https") || address.Query.Length > 0
    || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
{
    PrintUsage(Console.Error);
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    BaseAddress = new Uri(address.AbsoluteUri.TrimEnd('/') + "/"),
    Timeout = TimeSpan.FromSeconds(30)
};
var client = new CentralApiClient(http);
var runtime = new CentralAgentRuntime(client);
var output = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var ct = stop.Token;

try
{
    switch (args[0])
    {
        case "approve" or "reject" when args.Length == 4:
            var decision = new CentralProposalDecision(args[0] == "approve", args[3]);
            var proposal = await client.DecideProposalAsync(args[2], decision, ct);
            Console.WriteLine(JsonSerializer.Serialize(proposal, output));
            return proposal.Status == (decision.Approve ? "Approved" : "Rejected") ? 0 : 1;
        case "read" when args.Length == 4 && ulong.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var revision):
            Console.WriteLine(JsonSerializer.Serialize(await client.GetElementAsync(args[2], revision, ct), output));
            return 0;
        case "propose" or "watch" or "apply-create" when args.Length is 5 or 6:
            var maxDepth = 10;
            if (args.Length == 6 && (!int.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out maxDepth)
                                     || maxDepth is < 1 or > 10))
                throw new ArgumentException("Глубина подграфа должна быть целым числом от 1 до 10.");
            var agentJson = await File.ReadAllTextAsync(args[4], ct);
            if (args[0] == "apply-create")
            {
                var creation = await runtime.ApplyCreateAsync(args[2], args[3], agentJson, maxDepth, ct);
                Console.WriteLine(JsonSerializer.Serialize(creation, output));
                return 0;
            }
            if (args[0] == "watch")
                Console.Error.WriteLine("Ожидание нового совпадения. Остановить: Ctrl+C.");
            var evaluation = args[0] == "watch"
                ? await runtime.WatchAsync(args[2], args[3], agentJson, TimeSpan.FromSeconds(1), maxDepth, ct)
                : await runtime.ProposeAsync(args[2], args[3], agentJson, maxDepth, ct);
            Console.WriteLine(JsonSerializer.Serialize(evaluation, output));
            return evaluation.Proposal is { Status: "Conflicted" or "Rejected" } ? 1 : 0;
        default:
            PrintUsage(Console.Error);
            return 2;
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}
catch (Exception error) when (error is HttpRequestException or IOException or JsonException or RuleException
                                  or NotSupportedException or ArgumentException or ChangeSetRejectedException
                                  or OperationCanceledException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void PrintUsage(TextWriter writer) => writer.WriteLine("""
    propose      <api-url> <root-id> <agent-id> <agent.json> [depth]
    watch        <api-url> <root-id> <agent-id> <agent.json> [depth]
    apply-create <api-url> <root-id> <agent-id> <agent.json> [depth]
    approve      <api-url> <proposal-id> <reviewer>
    reject       <api-url> <proposal-id> <reviewer>
    read         <api-url> <element-id> <revision>
    """);
