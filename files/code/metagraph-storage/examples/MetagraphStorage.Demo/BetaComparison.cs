using System.Diagnostics;
using System.Globalization;
using MetagraphAgents.Net;
using MetagraphAgents.Rules;

namespace MetagraphAgents.Demo;

internal static class BetaComparison
{
    private const int Repetitions = 3;
    private const int Warmup = 30;
    private const int Samples = 120;

    public static void Run(TextWriter output)
    {
        output.WriteLine("scenario,mode,rep,first_mode,rules,vertices,edges,seed,warmup,changes," +
            "startup_ms,startup_alloc_bytes,update_p50_us,update_p95_us,update_avg_alloc_bytes," +
            "update_p50_alloc_bytes,update_p95_alloc_bytes,beta_nodes,beta_partial_tokens_initial," +
            "beta_partial_tokens_final,beta_partial_tokens_peak,beta_tokens_peak,active_matches_final,verified_states");
        foreach (var workload in BetaComparisonWorkloads.Create(Warmup + Samples))
        {
            // Exercise compilation, filling, and updates before collecting startup and update samples.
            RunPair(workload, repeat: 0, Warmup, output: null);
            for (var repeat = 1; repeat <= Repetitions; repeat++)
                RunPair(workload, repeat, Warmup + Samples, output);
        }
    }

    private static void RunPair(BetaWorkload workload, int repeat, int steps, TextWriter? output)
    {
        // Build separate working memories from the same immutable stream. Replay costs are outside the measurements.
        var treatMemory = new WorkingMemory();
        var betaMemory = new WorkingMemory();
        treatMemory.Apply(0, workload.Graph.Snapshot);
        betaMemory.Apply(0, workload.Graph.Snapshot);

        var treatFirst = repeat % 2 == 1;
        (Sample Cost, (RuleNetwork Network, NetworkDelta Delta) Result) treatSetup;
        (Sample Cost, (BetaRuleNetwork Network, NetworkDelta Delta) Result) betaSetup;
        if (treatFirst)
        {
            treatSetup = Measure(StartTreat, (treatMemory, workload.Agent));
            betaSetup = Measure(StartBeta, (betaMemory, workload.Agent));
        }
        else
        {
            betaSetup = Measure(StartBeta, (betaMemory, workload.Agent));
            treatSetup = Measure(StartTreat, (treatMemory, workload.Agent));
        }

        var (treat, treatStartupDelta) = treatSetup.Result;
        var (beta, betaStartupDelta) = betaSetup.Result;
        var initialPartialTokens = beta.BetaPartialTokenCount;
        var peakPartialTokens = initialPartialTokens;
        var verifier = new MatchVerifier(workload.Name, repeat);
        var finalActive = verifier.Check(0, treat.AllActive(), beta.AllActive(), treatStartupDelta, betaStartupDelta);

        var treatSamples = new Sample[Samples];
        var betaSamples = new Sample[Samples];
        Func<CommitChange, NetworkDelta> applyTreat = treat.Apply;
        Func<CommitChange, NetworkDelta> applyBeta = beta.Apply;
        for (var index = 0; index < steps; index++)
        {
            var change = workload.Updates[index];
            var treatChange = treatMemory.Apply(change.CommitSeq, [change]);
            var betaChange = betaMemory.Apply(change.CommitSeq, [change]);
            (Sample Cost, NetworkDelta Result) treatUpdate;
            (Sample Cost, NetworkDelta Result) betaUpdate;
            if (treatFirst == (index % 2 == 0))
            {
                treatUpdate = Measure(applyTreat, treatChange);
                betaUpdate = Measure(applyBeta, betaChange);
            }
            else
            {
                betaUpdate = Measure(applyBeta, betaChange);
                treatUpdate = Measure(applyTreat, treatChange);
            }

            finalActive = verifier.Check(index + 1, treat.AllActive(), beta.AllActive(), treatUpdate.Result, betaUpdate.Result);
            peakPartialTokens = Math.Max(peakPartialTokens, beta.BetaPartialTokenCount);
            if (index < Warmup) continue;
            treatSamples[index - Warmup] = treatUpdate.Cost;
            betaSamples[index - Warmup] = betaUpdate.Cost;
        }

        if (output is null) return;
        var firstMode = treatFirst ? "treat" : "beta";
        var treatRetention = new Retention(0, 0, 0, 0, 0);
        var betaRetention = new Retention(beta.BetaNodeCount, initialPartialTokens, beta.BetaPartialTokenCount,
            peakPartialTokens, beta.PeakBetaTokenCount);
        Print("treat", treatSetup.Cost, treatSamples, treatRetention);
        Print("beta", betaSetup.Cost, betaSamples, betaRetention);

        void Print(string mode, Sample setup, Sample[] updates, Retention retention)
        {
            var times = updates.Select(update => update.ElapsedMicroseconds).Order().ToArray();
            var allocations = updates.Select(update => update.AllocatedBytes).Order().ToArray();
            var p50 = PercentileIndex(updates.Length, 0.50);
            var p95 = PercentileIndex(updates.Length, 0.95);
            var common = FormattableString.Invariant(
                $"{workload.Name},{mode},{repeat},{firstMode},{workload.Agent.Rules.Count},{workload.Graph.Vertices},{workload.Graph.Edges},{BetaComparisonWorkloads.Seed},{Warmup},{Samples}");
            var performance = FormattableString.Invariant(
                $"{setup.ElapsedMicroseconds / 1000:F4},{setup.AllocatedBytes},{times[p50]:F3},{times[p95]:F3},{allocations.Average():F2},{allocations[p50]},{allocations[p95]}");
            var state = FormattableString.Invariant(
                $"{retention.Nodes},{retention.InitialPartials},{retention.FinalPartials},{retention.PeakPartials},{retention.PeakTokens},{finalActive},{steps + 1}");
            output.WriteLine($"{common},{performance},{state}");
        }
    }

    private delegate CompiledRule CompileRule(string ruleId, string agentId, AgentDef agent, RuleDef rule, int order,
        IReadOnlyList<string>? scope);

    private static CompiledRule[] CompileRules(AgentDef agent, CompileRule compile)
    {
        var rules = new CompiledRule[agent.Rules.Count];
        for (var index = 0; index < rules.Length; index++)
            rules[index] = compile(index.ToString(CultureInfo.InvariantCulture), "benchmark", agent, agent.Rules[index], index, null);
        return rules;
    }

    private static (RuleNetwork Network, NetworkDelta Delta) StartTreat((WorkingMemory Memory, AgentDef Agent) input)
    {
        var network = new RuleNetwork(input.Memory);
        return (network, network.FillNew(CompileRules(input.Agent, network.Compile)));
    }

    private static (BetaRuleNetwork Network, NetworkDelta Delta) StartBeta((WorkingMemory Memory, AgentDef Agent) input)
    {
        var network = new BetaRuleNetwork(input.Memory);
        return (network, network.FillNew(CompileRules(input.Agent, network.Compile)));
    }

    private readonly record struct Sample(double ElapsedMicroseconds, long AllocatedBytes);
    private readonly record struct Retention(int Nodes, int InitialPartials, int FinalPartials, int PeakPartials, int PeakTokens);

    private static (Sample Cost, TOutput Result) Measure<TInput, TOutput>(Func<TInput, TOutput> operation, TInput input)
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var result = operation(input);
        var end = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var elapsed = (end - start) * (1_000_000.0 / Stopwatch.Frequency);
        return (new Sample(elapsed, allocated), result);
    }

    private static int PercentileIndex(int count, double percentile) => (int)Math.Ceiling(count * percentile) - 1;

    private sealed class MatchVerifier(string scenario, int repeat)
    {
        private readonly List<(string Rule, string Key)> _treat = [];
        private readonly List<(string Rule, string Key)> _beta = [];
        private static readonly Comparer<(string Rule, string Key)> KeyOrder = Comparer<(string Rule, string Key)>.Create((left, right) =>
        {
            var order = StringComparer.Ordinal.Compare(left.Rule, right.Rule);
            return order == 0 ? StringComparer.Ordinal.Compare(left.Key, right.Key) : order;
        });

        public int Check(int step, IEnumerable<Match> treatMatches, IEnumerable<Match> betaMatches,
            NetworkDelta treatDelta, NetworkDelta betaDelta)
        {
            var active = CheckKeys(step, "active", treatMatches, betaMatches);
            CheckKeys(step, "activated", treatDelta.Activated, betaDelta.Activated);
            CheckKeys(step, "retracted", treatDelta.Retracted, betaDelta.Retracted);
            return active;
        }

        private int CheckKeys(int step, string set, IEnumerable<Match> treatMatches, IEnumerable<Match> betaMatches)
        {
            SortKeys(_treat, treatMatches);
            SortKeys(_beta, betaMatches);
            for (var index = 0; index < Math.Min(_treat.Count, _beta.Count); index++)
                if (_treat[index] != _beta[index])
                    throw new InvalidOperationException($"{scenario}, rep {repeat}, step {step}, {set}: TREAT {_treat[index]}, beta {_beta[index]}.");
            if (_treat.Count != _beta.Count)
                throw new InvalidOperationException($"{scenario}, rep {repeat}, step {step}, {set}: TREAT count {_treat.Count}, beta count {_beta.Count}.");
            return _treat.Count;
        }

        private static void SortKeys(List<(string Rule, string Key)> keys, IEnumerable<Match> matches)
        {
            keys.Clear();
            foreach (var match in matches) keys.Add((match.RuleId, match.Key));
            keys.Sort(KeyOrder);
        }
    }
}
