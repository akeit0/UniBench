using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace UniBench.Cli;

internal static class Pilot
{
    private const string Usage = """
        unibench pilot BASELINE.json CANDIDATE.json --detect-percent P [--power 0.8] [--max-blocks 200] [--out DIR] [--format text|json]
        unibench pilot --player PLAYER --baseline-case A --candidate-case B --detect-percent P [pilot options]
        unibench pilot --baseline-player A --candidate-player B (--startup | --case ID | --filter GLOB | --all)
          --detect-percent P [--blocks 6] [other compare collection options]
        --detect-percent is the total slowdown to detect, above the recorded practical threshold.
        Import two run files or two suite indexes, or collect at least 6 pilot blocks per case.
        For build-to-build spread, repeat --rebuild-pair BASELINE.json CANDIDATE.json with independent rebuilds of the same sources.
        A build-bound pilot withholds the main plan.
        The sign-interval planner writes pilot.json and, when feasible, a new main experiment.json.
        Use compare --plan for a saved plan, or compare --auto to plan and measure in one command.
        --max-blocks caps main blocks per case (1–1000). Exit 3 if the target is out of reach under the cap.
        """;

    private sealed record Request(ComparisonOptions Collection, decimal Detect, decimal Power, int Maximum,
        string Output, bool Json, bool Ci, List<(string A, string B)> Rebuilds)
    {
        internal void CheckDesign(Gate gate, int blocks)
        {
            if (Detect <= gate.ThresholdPercent) throw new ArgumentException("--detect-percent must exceed the practical slowdown threshold.");
            if (blocks < 6) throw new ArgumentException("Use at least 6 pilot blocks per case to estimate launch variation.");
        }
    }

    private static Request Parse(string[] args)
    {
        var forwarded = new List<string>();
        List<(string A, string B)> rebuilds = [];
        HashSet<string> seen = [];
        decimal detect = 0, power = 0.80m;
        int max = 200;
        string output = "artifacts", pilotFormat = "text";
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            string Value() => ++i < args.Length && !args[i].StartsWith("--") ? args[i] : throw new ArgumentException("Missing value for " + key);
            decimal Number() => decimal.TryParse(Value(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                ? value : throw new ArgumentException("Invalid decimal for " + key);
            if (key is "--run" or "--ask" or "--ci" or "--auto" or "--plan") throw new ArgumentException("pilot only creates plans. Use compare --auto or compare --plan for collection.");
            if (key == "--rebuild-pair") { rebuilds.Add((Value(), Value())); continue; }
            if (key is not ("--detect-percent" or "--power" or "--max-blocks" or "--out" or "--format"))
            {
                forwarded.Add(key);
                if (key.StartsWith("--") && key is not ("--startup" or "--all" or "--headless" or "--timeline" or "--short"))
                    forwarded.Add(Value());
                continue;
            }
            if (!seen.Add(key)) throw new ArgumentException("Repeated option: " + key);
            switch (key)
            {
                case "--detect-percent": detect = Number(); break;
                case "--power": power = Number(); break;
                case "--max-blocks":
                    if (!int.TryParse(Value(), out max) || max is < 1 or > 1000) throw new ArgumentException("--max-blocks accepts 1–1000.");
                    break;
                case "--out": output = Value(); break;
                case "--format":
                    pilotFormat = Value();
                    if (pilotFormat is not ("text" or "json")) throw new ArgumentException("pilot --format accepts text or json. Use compare for Markdown.");
                    break;
            }
        }
        bool json = pilotFormat == "json";
        if (detect <= 0 || power is <= 0.5m or >= 1)
            throw new ArgumentException(Usage);
        if (forwarded.Contains("--timeline"))
            throw new ArgumentException("Use compare for timeline reports.");
        bool saved = forwarded.Count == 2 && forwarded.All(arg => !arg.StartsWith("--", StringComparison.Ordinal));
        if (!saved && !forwarded.Contains("--blocks")) forwarded.AddRange(["--blocks", "6"]);
        var options = ComparisonOptions.Parse(forwarded.ToArray(), pilot: true);
        bool live = options.Files.Count == 0;
        if (!live && !saved)
            throw new ArgumentException("For saved data, pass two evidence files and sizing options. Execute the resulting plan with compare --plan.");
        return new(options, detect, power, max, output, json, false, rebuilds);
    }

    internal static async Task<int> Command(string[] args)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Usage); return 0; }
        var request = Parse(args);
        return await Execute(request);
    }

    internal static Task<int> Auto(ComparisonOptions options)
    {
        options.Budget ??= new MeasurementBudget(180);
        bool ci = options.Ci;
        options.Ci = false; // Preliminary pairs estimate noise and never enter the main gate.
        options.Blocks = options.PilotBlocks;
        return Execute(new(options, options.DetectPercent, options.Power, options.MaximumBlocks, options.Out,
            options.Json, ci, []));
    }

    private static async Task<int> Execute(Request request)
    {
        var options = request.Collection;
        bool live = options.Files.Count == 0;
        string root = Path.GetFullPath(Path.Combine(request.Output, $"pilot-{Guid.NewGuid():N}"));
        double? elapsed = null;
        string baseline, candidate;
        if (live)
        {
            request.CheckDesign(options.ResolveGate(null), options.Blocks);
            options.Out = Path.Combine(root, "preliminary");
            var timer = Stopwatch.StartNew();
            try { (baseline, candidate) = await Comparison.Collect(options, (request.Maximum, request.Power)); }
            catch (InsufficientPlan early) { return early.Report(request.Json); }
            catch (StoppedPilot stop)
            {
                var result = stop.Result;
                string path = Path.Combine(root, "preliminary-result.json");
                Program.Save(path, result);
                Console.Error.WriteLine("Preliminary comparison: " + path);
                if (request.Json) Console.WriteLine(JsonSerializer.Serialize(result, Program.Json));
                else Markdown.Compare(result);
                return result.Verdict == "incompatible" ? ExitCodes.Failure : ExitCodes.Undecided;
            }
            catch (OperationCanceledException) when (options.Budget?.Expired == true) { return options.Budget.Report(request.Json); }
            elapsed = timer.Elapsed.TotalSeconds;
        }
        else (baseline, candidate) = (options.Files[0], options.Files[1]);

        List<PilotCase> cases = [];
        var observed = new Dictionary<string, (Evidence A, Evidence B)>(StringComparer.Ordinal);
        var pilot = ExperimentPlan.FromRuns(baseline, candidate, inspect: (a, b) =>
        {
            var gate = a.Pairing!.Gate;
            request.CheckDesign(gate, a.Values.Length);
            cases.Add(PilotSizing.Describe(a, b, gate, request.Detect));
            observed.Add(cases[^1].CaseId ?? "", (a, b));
        });
        AddRebuilds(request.Rebuilds, pilot, observed, cases);
        for (int i = 0; i < cases.Count; i++)
            cases[i] = cases[i] with { BuildSpread = PilotSizing.MeasureBuildSpread(cases[i], pilot.Settings.Gate) };
        // Layout differences between builds are fixed for every launch of a build, so more pairs cannot
        // average them away. A main run could then not tell a code change from a lucky or unlucky build.
        bool buildBound = cases.Any(c => c.BuildSpread?.ExceedsThreshold == true);
        int? blocks = PilotSizing.Recommend(cases, pilot.Settings.Gate, (double)request.Power, request.Maximum);
        long? launches = 2L * blocks * cases.Count;
        double? seconds = elapsed * blocks / pilot.Settings.Blocks;
        Directory.CreateDirectory(root);
        bool overBudget = false;
        string? stopReason = null;
        if (pilot.Settings.Gate.CheckMeasurementQuality)
        {
            stopReason = observed.Values.Select(pair => pair.A.PairedQualityIssue ?? pair.B.PairedQualityIssue).FirstOrDefault(issue => issue != null);
            if (stopReason == null && blocks == null) stopReason = "Target power is out of reach under the block cap.";
            else if (stopReason == null && seconds is double estimate && options.Budget?.Fits(estimate) == false)
            {
                overBudget = true;
                stopReason = "The projected main collection exceeds the remaining wall-time budget.";
            }
        }
        string? planPath = null;
        // A valid but over-budget forecast is still a reusable plan for a later job.
        if (!buildBound && blocks is int n && (stopReason == null || overBudget))
        {
            var schedules = pilot.Cases.Select(c =>
            {
                int seed = RandomNumberGenerator.GetInt32(int.MaxValue);
                return c with { Seed = seed, Order = BlockSchedule.Create(n, seed) };
            }).ToArray();
            planPath = Path.Combine(root, "experiment.json");
            Program.Save(planPath, pilot with { Settings = pilot.Settings with { Blocks = n }, Cases = schedules });
        }
        var report = new { type = FileFormat.Pilot, schema = FileFormat.Version, baseline = Path.GetFullPath(baseline), candidate = Path.GetFullPath(candidate),
            rebuildPairs = request.Rebuilds.Select(r => new { baseline = Path.GetFullPath(r.A), candidate = Path.GetFullPath(r.B) }),
            stopReason, gate = pilot.Settings.Gate, buildBound, detectPercent = request.Detect, targetPower = request.Power, maxBlocks = request.Maximum, recommendedBlocks = blocks,
            mainLaunches = launches, pilotSeconds = elapsed, estimatedMainSeconds = seconds, planPath, cases };
        string reportPath = Path.Combine(root, "pilot.json");
        Program.Save(reportPath, report);
        Console.Error.WriteLine("Pilot report: " + reportPath);
        PrintForecast(cases, pilot.Settings.Gate, blocks, launches, seconds, planPath, request);
        if (stopReason != null)
        {
            Console.Error.WriteLine(stopReason);
            if (request.Json) Console.WriteLine(options.Auto
                ? JsonSerializer.Serialize(new { verdict = "insufficient", reason = stopReason, pilot = reportPath, recommendedBlocks = blocks, estimatedMainSeconds = seconds, planPath }, Program.Json)
                : JsonSerializer.Serialize(report, Program.Json));
            return ExitCodes.Undecided;
        }
        if (buildBound)
            Console.Error.WriteLine($"Paired ratios across rebuilds differ by at least the {pilot.Settings.Gate.ThresholdPercent}% gate. " +
                "The observed range includes session variation. Compare several independent builds at the same gate." +
                " Main plan withheld.");
        if (planPath == null || !options.Auto)
        {
            if (request.Json) Console.WriteLine(JsonSerializer.Serialize(report, Program.Json));
            return planPath == null ? ExitCodes.Undecided : ExitCodes.Success;
        }
        List<string> main = ["--plan", planPath, "--baseline-player", options.Baseline!, "--candidate-player", options.Candidate!, "--out", Path.Combine(root, "main")];
        if (options.Device != null) main.AddRange(["--device", options.Device]);
        if (request.Json) main.AddRange(["--format", "json"]);
        if (request.Ci) main.Add("--ci");
        if (options.Timeline) main.Add("--timeline");
        return await Comparison.Command(main.ToArray(), options.Budget);
    }

    private static void PrintForecast(List<PilotCase> cases, Gate gate, int? blocks, long? launches,
        double? seconds, string? planPath, Request request)
    {
        foreach (var c in cases)
        {
            static string Spread(double? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) + "%" : "n/a";
            string label = c.Cases is { } pair ? $"{pair.Baseline} → {pair.Candidate}" : c.CaseId ?? "startup";
            Console.Error.WriteLine($"{label}: within-launch MAD A/B {Spread(c.Baseline.WithinLaunchMadPercent)}/{Spread(c.Candidate.WithinLaunchMadPercent)}, " +
                $"between-launch MAD A/B {Spread(c.Baseline.BetweenLaunchMadPercent)}/{Spread(c.Candidate.BetweenLaunchMadPercent)}, paired MAD {Spread(c.PairedMadPercent)}.");
            if (c.Baseline.WithinLaunchHalfChangePercent.HasValue || c.Candidate.WithinLaunchHalfChangePercent.HasValue)
                Console.Error.WriteLine($"  First-to-last half within a launch, typical absolute change A/B: {Spread(c.Baseline.WithinLaunchHalfChangePercent)}/{Spread(c.Candidate.WithinLaunchHalfChangePercent)}.");
            if (c.BuildPairs.Length > 1)
            {
                var a = c.BuildPairs.Select(b => b.BaselineMedian).ToArray();
                var b = c.BuildPairs.Select(b => b.CandidateMedian).ToArray();
                Console.Error.WriteLine(FormattableString.Invariant(
                    $"  {c.BuildPairs.Length} independent build pairs: baseline medians {a.Min():G5}–{a.Max():G5}, candidate {b.Min():G5}–{b.Max():G5} {c.Unit}."));
                if (c.BuildSpread is { } spread)
                    Console.Error.WriteLine(FormattableString.Invariant(
                        $"  Build spread {spread.Percent:0.##}% in {spread.Basis}{(spread.ExceedsThreshold ? $", at or above the {gate.ThresholdPercent}% gate" : "")}."));
            }
            Console.Error.WriteLine(FormattableString.Invariant(
                $"  {c.AboveThreshold}/{c.PilotBlocks} pilot ratios exceed the {gate.ThresholdPercent}% gate after shifting to the target."));
            if (c.EstimatedPower is double achieved)
                Console.Error.WriteLine(FormattableString.Invariant($"  Modeled detection probability at the proposed count: {achieved:P1}."));
            if (c.Warnings.Length > 0) Console.Error.WriteLine($"  {c.Warnings.Length} pilot warnings recorded in pilot.json.");
        }
        if (request.Rebuilds.Count == 0) Console.Error.WriteLine("One build pair observed. Supply independent rebuild pairs to estimate build variation.");
        if (blocks.HasValue)
        {
            string time = seconds.HasValue ? FormattableString.Invariant($", approximately {seconds:F0} s at pilot speed") : "";
            Console.Error.WriteLine(FormattableString.Invariant($"Main collection: {blocks} fresh pairs per case, {launches} player launches{time}. Target {request.Detect}% slowdown at {request.Power:P0} modeled power per case."));
            Console.Error.WriteLine("This estimate assumes independent launch pairs with pilot-like noise.");
            if (planPath != null) Console.Error.WriteLine("Main plan: " + planPath);
        }
        else Console.Error.WriteLine($"No common block count meets the requested power through --max-blocks {request.Maximum}.");
    }

    private static void AddRebuilds(List<(string A, string B)> paths, ExperimentPlan primary,
        Dictionary<string, (Evidence A, Evidence B)> observed, List<PilotCase> cases)
    {
        if (paths.Count == 0) return;
        var seenBuilds = observed.ToDictionary(p => p.Key, p => new HashSet<string>
            { p.Value.A.Conditions["buildGuid"], p.Value.B.Conditions["buildGuid"] });
        var experiments = observed.Values.Select(p => p.A.Pairing!.Experiment).ToHashSet();
        foreach (var path in paths)
        {
            Dictionary<string, BuildObservation> medians = [];
            var other = ExperimentPlan.FromRuns(path.A, path.B, inspect: (a, b) =>
            {
                string id = a.Conditions.GetValueOrDefault("case") ?? "";
                if (!observed.TryGetValue(id, out var first)) throw new InvalidDataException("Different case in rebuild pilot: " + id);
                if (!experiments.Add(a.Pairing!.Experiment)) throw new InvalidDataException("Supply independently rebuilt experiments for " + id);
                if ((first.A.Conditions["buildGuid"] == first.B.Conditions["buildGuid"]) != (a.Conditions["buildGuid"] == b.Conditions["buildGuid"]))
                    throw new InvalidDataException("Rebuild pairs must preserve the original same-build or separate-build design.");
                if (primary.Settings.Gate.CheckMeasurementQuality && (a.PairedQualityIssue ?? b.PairedQualityIssue) is { } issue)
                    throw new InvalidDataException($"Invalid rebuild pilot for {id}: {issue}");
                var comparison = Comparison.Analyze(a, b, new ComparisonOptions(), 1);
                if (comparison.PairChanges == null) throw new InvalidDataException("Invalid rebuild pilot: " + comparison.Reason);
                foreach (var (original, next) in new[] { (first.A, a), (first.B, b) })
                {
                    // A revision label can be absent or user-supplied. Compare the source evidence separately
                    // from the build GUID and builder module, which can change on a genuine rebuild.
                    if (original.Provenance?.SameBenchmark(next.Provenance) != true)
                        throw new InvalidDataException($"Rebuild pilot differs in recorded source provenance for {id}.");
                    foreach (string key in original.Conditions.Keys.Union(next.Conditions.Keys))
                        if (key != "buildGuid" && original.Conditions.GetValueOrDefault(key) != next.Conditions.GetValueOrDefault(key))
                            throw new InvalidDataException($"Rebuild pilot differs in {key} for {id}.");
                    if (seenBuilds[id].Contains(next.Conditions["buildGuid"])) throw new InvalidDataException("Supply independently rebuilt players for " + id);
                }
                seenBuilds[id].UnionWith([a.Conditions["buildGuid"], b.Conditions["buildGuid"]]);
                medians.Add(id, BuildObservation.From(comparison));
            });
            if (other.Settings.Gate != primary.Settings.Gate || other.BaselineRevision != primary.BaselineRevision ||
                other.CandidateRevision != primary.CandidateRevision || medians.Count != cases.Count)
                throw new InvalidDataException("Rebuild pilots must match the original cases, source revisions and gate.");
            for (int i = 0; i < cases.Count; i++)
            {
                var c = cases[i];
                cases[i] = c with { BuildPairs = [.. c.BuildPairs, medians[c.CaseId ?? ""]] };
            }
        }
    }
}
