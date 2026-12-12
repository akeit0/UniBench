using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace UniBench.Cli;

internal sealed class InsufficientPlan(Gate gate, int blocks, int? minimum, string? reason = null)
    : Exception(reason ?? $"No measurements collected. The plan allows {blocks} paired blocks per case. " +
        $"At confidence {gate.Confidence} with a family of {gate.FamilySize}, at least {minimum} are required.")
{
    internal int Report(bool json)
    {
        Console.Error.WriteLine(Message);
        if (json) Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            { verdict = "insufficient", reason = Message, gate, blocks, minimumBlocks = minimum, measuredLaunches = 0 }, Program.Json));
        return ExitCodes.Undecided;
    }
}

internal sealed class StoppedPilot(ComparisonResult result) : Exception(result.Reason)
{
    internal ComparisonResult Result => result;
}

internal static class PairedCollection
{
    internal static async Task<(string Baseline, string Candidate)> Collect(ComparisonOptions options, CancellationToken cancel, (int Maximum, decimal Power)? pilot)
    {
        var plan = options.Plan;
        if (options.Ci && plan?.Settings.Gate.CheckMeasurementQuality == false)
            throw new InsufficientPlan(plan.Settings.Gate, options.Blocks, null, "CI requires a plan with measurement quality checks. No measurements collected.");
        void CheckBudget(int caseCount)
        {
            long pairs = options.Blocks;
            int limit = pilot?.Maximum ?? options.Blocks;
            var requested = options.ResolveGate(null, caseCount);
            int required = requested.MinimumBlocksForInterval();
            if ((pilot != null || options.Ci) && limit < required) throw new InsufficientPlan(requested, limit, required);
            if (pilot is { } sizing)
            {
                double best = (options.Blocks + 1.0) / (options.Blocks + 2.0);
                int? bestCount = PilotSizing.FirstCount(requested, best, (double)sizing.Power, 1000);
                if (bestCount == null || limit < bestCount)
                    throw new InsufficientPlan(requested, limit, bestCount,
                        $"Even a pilot with every pair above the boundary cannot reach target power within {limit} main pairs. No measurements collected.");
                if (options.Auto) pairs += bestCount.Value;
            }
            if (options.Budget?.CooldownLimit(2L * pairs * caseCount, options.Cooldown) is string reason)
                throw new InsufficientPlan(requested, limit, null, reason);
        }
        // For filters the explicit IDs are a lower bound until the first catalog is read.
        CheckBudget(plan?.Cases.Length ?? Math.Max(1, options.Selection.Ids.Distinct().Count()));
        var device = options.Device == null ? null : await IosDevice.Resolve(options.Device, cancel);
        using var reservation = device?.Reserve();
        var baseline = device == null ? await Program.ResolvePlayer(options.Baseline!) : new PlayerTarget(options.Baseline!);
        var candidate = device == null ? await Program.ResolvePlayer(options.Candidate!) : new PlayerTarget(options.Candidate!);
        (string BuildGuid, CaseInfo Work)? caseContract = null;
        if (plan != null && LaunchAffinity.Observed() != plan.Settings.Affinity)
            throw new ArgumentException($"Experiment plan requires CPU affinity {plan.Settings.Affinity}, observed {LaunchAffinity.Observed()}.");
        int seed = options.Seed ?? RandomNumberGenerator.GetInt32(int.MaxValue);
        Guid experiment = Guid.NewGuid();
        string root = Path.GetFullPath(Path.Combine(options.Out, $"compare-{experiment:N}"));
        string a = Path.Combine(root, "baseline"), b = Path.Combine(root, "candidate");
        bool suite = plan?.Suite ?? options.Selection.IsSuite;
        string[] ids = [options.Selection.Ids.FirstOrDefault() ?? ""];
        if (options.Cases is { } cases)
        {
            if (!string.Equals(baseline.Path, candidate.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("A case pair must use the same player for both arms.");
            var catalog = await Steady.Catalog(baseline, Path.Combine(root, "catalog"), options.Timeout, options.Headless, cancel, device);
            CaseInfo Find(string id) => catalog.cases.SingleOrDefault(c => c.id == id)
                ?? throw new ArgumentException($"Case '{id}' was not found in the player catalog.");
            var expectedWork = Find(cases.Baseline);
            if (string.IsNullOrWhiteSpace(expectedWork.inputId) || string.IsNullOrWhiteSpace(expectedWork.validationRule))
                throw new ArgumentException("Case pairs require an explicit inputId and validationRule on both cases.");
            if (!expectedWork.SameWork(Find(cases.Candidate)))
                throw new ArgumentException("Case pair workload differs in input, validation, parameters, unit, operations, kind, fixture mode or scope.");
            caseContract = (catalog.player.buildGuid, expectedWork);
        }
        if (plan != null)
        {
            ids = plan.Cases.Select(c => c.Id ?? "").ToArray();
            Directory.CreateDirectory(root);
            Program.Save(Path.Combine(root, "experiment.json"), plan);
        }
        else if (suite)
        {
            ids = await options.Selection.Discover(baseline, Path.Combine(a, "catalog"), options.Timeout, cancel, device);
            CheckBudget(ids.Length);
            var candidateIds = await options.Selection.Discover(candidate, Path.Combine(b, "catalog"), options.Timeout, cancel, device);
            SuiteIndex.RequireSameCases(ids, candidateIds);
        }
        var gate = options.ResolveGate(null, ids.Length);
        int minimum = gate.MinimumBlocksForInterval();
        if (options.Blocks < minimum)
            Console.Error.WriteLine($"Collecting {options.Blocks} paired blocks per case. A finite interval at the requested confidence " +
                $"and family size requires at least {minimum} blocks per case (--blocks {minimum}).");
        if (suite)
        {
            SuiteIndex.Write(a, ids, experiment, "baseline", gate);
            SuiteIndex.Write(b, ids, experiment, "candidate", gate);
        }
        string schedule = plan == null ? $"seed {seed}" : "saved block orders";
        Console.Error.WriteLine($"Paired evidence: {root} ({ids.Length} cases, family size {gate.FamilySize}, {schedule})");
        var seeds = new Random(seed);
        for (int i = 0; i < ids.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var planned = plan?.Cases[i];
            int caseSeed = planned?.Seed ?? (suite ? seeds.Next() : seed);
            string order = planned?.Order ?? BlockSchedule.Create(options.Blocks, caseSeed);
            var design = new Pairing(suite ? Guid.NewGuid() : experiment, "baseline", caseSeed, order, gate,
                suite ? experiment : null, suite ? ids.Length : null, plan?.BaselineRevision, plan?.CandidateRevision, options.Cases) { Preliminary = pilot.HasValue, StopAtUndecidableInterval = options.Ci && !pilot.HasValue };
            string leftDir = suite ? SuiteIndex.CaseDirectory(a, i) : a;
            string rightDir = suite ? SuiteIndex.CaseDirectory(b, i) : b;
            var leftQuality = gate.CheckMeasurementQuality ? new BatchQuality(options.Blocks) : null;
            var rightQuality = gate.CheckMeasurementQuality ? new BatchQuality(options.Blocks) : null;
            var left = Arm(leftDir, baseline, ids[i], design, options, cancel, device, planned?.Baseline, caseContract, leftQuality);
            var right = Arm(rightDir, candidate, options.Cases?.Candidate ?? ids[i], design with { Arm = "candidate" }, options, cancel, device, planned?.Candidate, caseContract, rightQuality);
            int rank = design.StopAtUndecidableInterval ? PairedStatistics.SignRank(order.Length, gate).Rank : 0;
            double boundary = Comparison.SlowdownBoundary(gate);
            int above = 0, within = 0;
            for (int block = 0; block < order.Length; block++)
            {
                var (first, second) = order[block] == 'A' ? (left, right) : (right, left);
                if (await first(block + 1, 2 * block + 1) is not double x ||
                    await second(block + 1, 2 * block + 2) is not double y) break;
                double ratio = order[block] == 'A' ? y / x : x / y;
                if (ratio > boundary) above++; else within++;
                bool straddles = rank > 0 && above >= rank && within >= rank;
                if (block + 1 == order.Length || (block > 0 && !straddles && x > 0 && y > 0 &&
                    leftQuality?.Issue() == null && rightQuality?.Issue() == null)) continue;
                var partial = Comparison.Analyze(ReadArm(leftDir), ReadArm(rightDir), options, ids.Length);
                if (partial.Verdict is "incompatible" or "inconclusive" or "insufficient")
                {
                    Console.Error.WriteLine($"{partial.Label}: stopped after {block + 1}/{order.Length} pairs. {partial.Reason}");
                    if (pilot.HasValue) throw new StoppedPilot(partial);
                    break;
                }
            }
        }
        string file = suite ? SuiteIndex.FileName : "run.json";
        return (Path.Combine(a, file), Path.Combine(b, file));
    }

    private static Evidence ReadArm(string directory)
    {
        string path = Path.Combine(directory, "run.json");
        using var doc = SuiteIndex.Open(path);
        return Evidence.Read(path, doc.RootElement);
    }

    private static Func<int, int, Task<double?>> Arm(string directory, PlayerTarget executable, string caseId, Pairing design,
        ComparisonOptions options, CancellationToken cancel, IosDevice? device, PlannedArm? plannedArm, (string BuildGuid, CaseInfo Work)? caseContract, BatchQuality? quality)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "run.json");
        string os = device?.Os ?? RuntimeInformation.OSDescription;
        string arch = device == null ? RuntimeInformation.ProcessArchitecture.ToString() : "Arm64";
        if (options.Startup)
        {
            var run = new Run(FileFormat.Version, Program.StartupMetric, Stopwatch.Frequency, executable.Path, os, arch, DateTimeOffset.UtcNow,
                options.Blocks, options.Timeout, options.Headless, [], Program.Version, options.Cooldown, LaunchAffinity.Observed(), design, Collector: Program.Collector, ExpectedGuid: executable.BuildGuid);
            RunArchive.Header(path, run);
            return async (block, sequence) =>
            {
                var trial = await Startup.Measure(run, block, directory, cancel);
                if (plannedArm != null && trial.Error == null) trial = trial with { Error = plannedArm.Check(trial.Player!, null) };
                RunArchive.Append(path, block, trial with { Sequence = sequence });
                cancel.ThrowIfCancellationRequested();
                if (trial.Error != null) Console.Error.WriteLine($"{design.Arm} block {block}: {trial.Error}");
                return trial.Error == null ? trial.Ticks * 1000d / run.Frequency : null;
            };
        }
        var steady = new SteadyRun(FileFormat.Version, Steady.PendingMetric, executable.Path, os, arch, DateTimeOffset.UtcNow, caseId,
            options.Profile, options.Blocks, options.Timeout, options.Headless, [], Program.Version, options.Cooldown, LaunchAffinity.Observed(), design, DeviceModel: device?.Model, Collector: Program.Collector, ExpectedGuid: executable.BuildGuid);
        RunArchive.Header(path, steady);
        return async (block, sequence) =>
        {
            var trial = await Steady.Launch("run", steady, block, directory, cancel, device);
            if (caseContract is { } contract && trial.Error == null &&
                (trial.Data!.player.buildGuid != contract.BuildGuid || !contract.Work.SameWork(trial.Data.cases.Single())))
                trial = trial with { Error = "Measured build or workload differs from the case-pair catalog." };
            if (plannedArm != null && trial.Error == null)
            {
                var data = trial.Data!;
                trial = trial with { Error = plannedArm.Check(Steady.VerifyPlayer(data.player), data) };
            }
            steady = RunArchive.Record(path, steady, trial with { Sequence = sequence });
            cancel.ThrowIfCancellationRequested();
            if (trial.Error != null)
            {
                Console.Error.WriteLine($"{design.Arm} block {block}: {trial.Error}");
                return null;
            }
            var values = Steady.MeasuredValues(trial.Data!);
            double median = Steady.Median(values);
            if (trial.Data is BatchResponse batch) quality?.Add(batch, values, median);
            return median;
        };
    }
}
