using System.Text.Json;

namespace UniBench.Cli;

internal sealed record Difference(string Dimension, string? Baseline, string? Candidate, string Disposition);
internal sealed record ArmSummary(string Path, Counts Launches, string Unit, double? Median,
    Dictionary<string, string> Conditions, string[] Warnings,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] CliIdentity? Collector,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] BuildSource? Provenance);
internal sealed record PairChanges(int Count, double MinPercent, double MaxPercent, double MedianAbsolutePercent)
{
    internal string Describe() => FormattableString.Invariant(
        $"Observed changes across {Count} pairs: {MinPercent:+0.00;-0.00;0.00}% to {MaxPercent:+0.00;-0.00;0.00}% (median absolute change {MedianAbsolutePercent:F2}%).");
}

internal sealed record ComparisonResult(int Schema, string Verdict, string Reason, string Metric, string? CaseId, string Unit,
    ArmSummary Baseline, ArmSummary Candidate, Gate Gate, Guid? Experiment, List<Difference> Differences,
    double? EffectRatio, RatioInterval? Interval, PairChanges? PairChanges)
{
    [System.Text.Json.Serialization.JsonPropertyOrder(-1)]
    public string Type { get; init; } = FileFormat.Comparison;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PairTimeline? Timeline { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CasePair? Cases { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SessionStability? Stability { get; init; }
    internal string Label => Cases is { } cases ? $"{cases.Baseline} → {cases.Candidate}" : CaseId ?? Metric;
    public double? ChangePercent => 100 * (EffectRatio - 1);
}

internal static class Comparison
{
    internal static async Task<int> Command(string[] args, MeasurementBudget? sharedBudget = null)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("""
                unibench compare BASELINE.json CANDIDATE.json [--ci] [--timeline] [--format md|json]
                unibench compare --player PLAYER --baseline-case ID --candidate-case ID [collection and reporting options]
                unibench compare --baseline-player A --candidate-player B (--startup | --case ID | --filter GLOB | --all)
                  [--short | --auto] [--budget SECONDS] [--blocks 12] [--seed N] [--threshold-percent 5] [--confidence 0.95]
                  [--family-size N] [--allow-change NAME[,NAME...]] [--headless] [--timeout-seconds 60] [--cooldown-ms 0] [--affinity MASK]
                  [--batches N | --measurement-ms N] [--target-ms N] [--warmup-ms N] [--warmup-batches N]
                  [--frames N] [--warmup-frames N] [--operations N] [--out DIR] [--ci] [--timeline] [--format md|json]

                unibench compare --plan PLAN.json (--baseline-player A --candidate-player B | --player PLAYER) [--device DEVICE] [--out DIR] [--ci] [--timeline] [--format md|json]
                Export a portable plan with unibench plan BASELINE.json CANDIDATE.json. A plan for a case pair
                runs both cases in one player and takes --player.

                With --device DEVICE, supply the bundle IDs of two benchmark apps installed on the same iOS device.
                Live collection writes baseline/run.json, candidate/run.json and comparison.json.
                Replay uses the recorded gate. Independently collected runs without block assignments are descriptive.
                Pilot measurements are preliminary. Use fresh main pairs for a CI decision.
                Repeat --case and --filter to select a suite. Suites write baseline/suite.json and candidate/suite.json.
                --timeline shows block order, observations and the change between the first and last halves of paired runs.
                Paired comparisons always check for session drift and launch order effects. Caveats do not change
                  the verdict or exit code. They are listed in the report and under stability in --format json.
                Quality checks cover warmup, calibration, harness share and persistent within-launch batch drift.
                Batch comparisons require at least 4 measured batches per launch to check drift.
                --quality warn keeps quality diagnostic. An irreversible quality failure stops at a pair boundary.
                CI also stops when every possible completed interval must cross the slowdown threshold.
                --short shortens each launch. --auto sizes fresh main pairs from a separate pilot
                  (--pilot-blocks 6, --max-blocks 200, --detect-percent 7, --power 0.8).
                --budget limits total live collection wall time, including the pilot. Reuse a saved --plan to skip sizing.
                Family size defaults to the selected case count.
                Live --ci exits before measurement if the block count cannot support the requested confidence
                  and family size. It reports the minimum count (7 blocks for one case at 95% confidence).
                Allowed changes: backend, burst, unity, il2cppCompilerConfiguration, il2cppCodeGeneration,
                  managedCodeVariant, managedStrippingLevel, incrementalGc, burstSafetyChecks.
                CI exit codes: 0 within threshold, 1 invalid/incompatible/incomplete, 2 regression, 3 undecided.
                """);
            return 0;
        }
        var options = ComparisonOptions.Parse(args);
        options.Budget ??= sharedBudget;
        if (options.Auto)
        {
            try { return await Pilot.Auto(options); }
            catch (OperationCanceledException) when (options.Budget?.Expired == true)
            { return options.Budget.Report(options.Json); }
        }
        string baseline, candidate;
        try
        {
            (baseline, candidate) = options.Files.Count == 2 ? (options.Files[0], options.Files[1]) : await Collect(options);
        }
        catch (InsufficientPlan early) { return early.Report(options.Json); }
        catch (OperationCanceledException)
        {
            if (options.Budget?.Expired == true) return options.Budget.Report(options.Json);
            Console.Error.WriteLine("Comparison cancelled. The completed launches were saved.");
            return 130;
        }
        string? output = options.Files.Count == 0 ? Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(baseline))!, "comparison.json") : null;
        using var baselineDoc = SuiteIndex.Open(baseline);
        using var candidateDoc = SuiteIndex.Open(candidate);
        var a = SuiteIndex.Read(baselineDoc.RootElement, baseline);
        var b = SuiteIndex.Read(candidateDoc.RootElement, candidate);
        if (a != null && b != null)
            return CompareSuite(baseline, candidate, a, b, options, output);
        if (a != null || b != null) throw new InvalidDataException("Compare two suite indexes or two run files.");
        var result = Analyze(Evidence.Read(baseline, baselineDoc.RootElement), Evidence.Read(candidate, candidateDoc.RootElement), options, 1);
        if (output != null) Program.Save(output, result);
        if (options.Json) Console.WriteLine(JsonSerializer.Serialize(result, Program.Json));
        else Markdown.Compare(result);
        return ExitCode(result.Verdict, options.Ci);
    }

    private static int ExitCode(string verdict, bool ci) => verdict switch
    {
        "invalid" or "incompatible" or "incomplete" => ExitCodes.Failure,
        "regression" when ci => ExitCodes.Regression,
        "descriptive" or "insufficient" or "inconclusive" when ci => ExitCodes.Undecided,
        _ => ExitCodes.Success
    };

    private static int CompareSuite(string baseline, string candidate, SuiteIndex a, SuiteIndex b, ComparisonOptions options, string? output)
    {
        SuiteIndex.RequireSameCases(a.Cases, b.Cases);
        bool paired = a.Experiment.HasValue && a.Experiment == b.Experiment;
        if (paired && (a.Arm != "baseline" || b.Arm != "candidate" || a.Gate != b.Gate))
            throw new InvalidDataException("Suite roles or recorded gates do not match.");
        var gate = options.ResolveGate(paired ? a.Gate : null, a.Cases.Length);
        var candidates = b.Runs(candidate);
        List<SuiteCaseResult> cases = [];
        foreach (var (id, path) in a.Runs(baseline))
        {
            try
            {
                var left = a.ReadEvidence(id, path);
                var right = b.ReadEvidence(id, candidates[id]);
                if (paired && left.Pairing!.Experiment != right.Pairing!.Experiment)
                    throw new InvalidDataException("Mismatched case experiment for " + id);
                var comparison = Analyze(left, right, options, a.Cases.Length);
                cases.Add(new(id, comparison.Verdict, comparison, null));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
            {
                cases.Add(new(id, "invalid", null, ex.Message));
            }
        }
        string[] priority = ["invalid", "incomplete", "incompatible", "regression", "insufficient", "inconclusive", "descriptive", "no-regression", "improvement"];
        string verdict = priority.First(v => cases.Any(c => c.Verdict == v));
        var suite = new { type = FileFormat.SuiteComparison, schema = FileFormat.Version, verdict, gate, baseline = Path.GetFullPath(baseline),
            candidate = Path.GetFullPath(candidate), cases };
        if (output != null) Program.Save(output, suite);
        if (options.Json) Console.WriteLine(JsonSerializer.Serialize(suite, Program.Json));
        else Markdown.CompareSuite(cases, gate, verdict, paired);
        return ExitCode(verdict, options.Ci);
    }

    internal static async Task<(string, string)> Collect(ComparisonOptions options, (int Maximum, decimal Power)? pilot = null)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        options.Budget?.Arm(cancel);
        Console.CancelKeyPress += handler;
        LaunchAffinity.Apply(options.Affinity);
        try { return await PairedCollection.Collect(options, cancel.Token, pilot); }
        finally { Console.CancelKeyPress -= handler; }
    }

    internal static ComparisonResult Analyze(Evidence a, Evidence b, ComparisonOptions options, int caseCount)
    {
        ValidateAssignments(a);
        ValidateAssignments(b);
        var pair = a.Pairing != null && a.Pairing.Experiment == b.Pairing?.Experiment ? a.Pairing : null;
        if (pair != null && (pair.Arm != "baseline" || b.Pairing != (pair with { Arm = "candidate" })))
            throw new InvalidDataException("Pairing plans or baseline/candidate roles do not match.");
        if (pair != null) a.RequireDistinctLaunches(b);
        var gate = options.ResolveGate(pair?.Gate, caseCount);

        ArmSummary Summary(Evidence e) => new(e.Path, e.Counts, e.Unit, e.Values.Length == 0 ? null : Steady.Median(e.Values),
            e.Conditions, e.Warnings, e.Collector, e.Provenance);
        var baseline = Summary(a);
        var candidate = Summary(b);
        List<Difference> differences = [];
        PairChanges? pairChanges = null;
        PairTimeline? timeline = null;
        SessionStability? stability = null;
        ComparisonResult Result(string verdict, string reason, double? ratio = null, RatioInterval? interval = null) =>
            new(FileFormat.Version, verdict, reason, a.Conditions["metric"], a.Conditions.GetValueOrDefault("case"), a.Unit,
                baseline, candidate, gate, pair?.Experiment, differences, ratio, interval, pairChanges) { Timeline = timeline, Cases = pair?.Cases, Stability = stability };
        bool complete = a.Counts.Complete && b.Counts.Complete;
        if (!complete && (pair == null || a.Values.Length == 0 || a.Values.Length != b.Values.Length))
            return Result("incomplete", "One or both runs contain failed or missing launches.");

        if (pair?.Cases != null && (string.IsNullOrWhiteSpace(a.Conditions.GetValueOrDefault("inputId")) ||
            string.IsNullOrWhiteSpace(a.Conditions.GetValueOrDefault("validationRule"))))
            return Result("incompatible", "Case pairs require an explicit inputId and validationRule.");

        var allowed = gate.AllowChange.Split(',');
        foreach (string key in a.Conditions.Keys.Union(b.Conditions.Keys).Order(StringComparer.Ordinal))
        {
            string? left = a.Conditions.GetValueOrDefault(key), right = b.Conditions.GetValueOrDefault(key);
            if (key is "hostOs" or "hostArchitecture" or "affinity" && (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)))
                return Result("incompatible", $"Missing comparison condition: {key}.");
            if (pair?.Cases != null && left != right)
            {
                differences.Add(new(key, left, right, key == "case" ? "declared case pair" : "incompatible"));
                continue;
            }
            if (key is ("il2cppCompilerConfiguration" or "il2cppCodeGeneration" or "managedCodeVariant" or "managedStrippingLevel" or "incrementalGc") &&
                (left == "unrecorded" || right == "unrecorded"))
                return Result("incompatible", $"Missing build setting: {key}.");
            if (key == "burstSafetyChecks" &&
                (a.Conditions["burst"] == "enabled" && left is not ("enabled" or "disabled") ||
                 b.Conditions["burst"] == "enabled" && right is not ("enabled" or "disabled")))
            {
                differences.Add(new(key, left, right, allowed.Contains(key) ? "declared change" : "unverified"));
                continue;
            }
            if (left != right)
            {
                bool declared = allowed.Contains(key);
                if (key == "scripts" && allowed.Contains("managedCodeVariant") &&
                    a.Conditions["managedCodeVariant"] != b.Conditions["managedCodeVariant"] &&
                    left == BuildSettingsMetadata.ExpectedScripts(a.Conditions["managedCodeVariant"]) &&
                    right == BuildSettingsMetadata.ExpectedScripts(b.Conditions["managedCodeVariant"]))
                    declared = true;
                if ((left == "not-applicable" || right == "not-applicable") &&
                    left != "unrecorded" && right != "unrecorded")
                {
                    if (key is "il2cppCompilerConfiguration" or "il2cppCodeGeneration" or "incrementalGc")
                        declared |= allowed.Contains("backend") && a.Conditions["backend"] != b.Conditions["backend"];
                    if (key == "burstSafetyChecks")
                        declared |= allowed.Contains("burst") && a.Conditions["burst"] != b.Conditions["burst"];
                }
                differences.Add(new(key, left, right, key == "buildGuid" ? "build identity" :
                    declared ? "declared change" : "incompatible"));
            }
        }
        if (differences.Any(d => d.Disposition == "incompatible"))
            return Result("incompatible", "Measurement conditions differ.");
        if (differences.Any(d => d.Disposition == "unverified"))
            return Result("incompatible", "Could not verify Burst safety checks. Declare --allow-change burstSafetyChecks to compare under that uncertainty.");
        if (a.Values.Concat(b.Values).Any(v => v <= 0 || !double.IsFinite(v)))
            return Result("insufficient", "Log ratios require positive, finite launch observations.");
        if (pair == null)
            return Result("descriptive", "The runs have no shared randomized block plan. The effect is the ratio of launch medians.",
                candidate.Median / baseline.Median);

        if (options.Timeline) timeline = PairTimeline.Create(a.Values, b.Values, pair.Order[..a.Values.Length]);
        var ratios = a.Values.Zip(b.Values, (x, y) => y / x).Order().ToArray();
        pairChanges = new(ratios.Length, 100 * (ratios[0] - 1), 100 * (ratios[^1] - 1),
            Steady.Median(ratios.Select(r => Math.Abs(100 * (r - 1))).ToArray()));
        if (complete) stability = SessionStability.Assess(a.Values, b.Values, pair.Order, gate);
        double effect = Math.Exp(Steady.Median(ratios.Select(r => Math.Log(r)).ToArray()));
        string? issue = gate.CheckMeasurementQuality ? a.PairedQualityIssue ?? b.PairedQualityIssue : null;
        if (!complete)
        {
            if (issue != null) return Result("inconclusive", issue, effect);
            if (pair.StopAtUndecidableInterval)
            {
                int rank = PairedStatistics.SignRank(pair.Order.Length, gate).Rank;
                double threshold = SlowdownBoundary(gate);
                if (rank > 0 && ratios.Length >= 2 * rank && ratios[rank - 1] <= threshold && ratios[^rank] > threshold)
                    return Result("inconclusive", $"At least {rank} pairs are already on each side of the decision. " +
                        "Every possible completed interval crosses the slowdown threshold.", effect);
            }
            return Result("incomplete", "The planned paired collection did not complete.", effect);
        }
        var interval = PairedStatistics.Interval(ratios, gate);
        if (issue != null) return Result("inconclusive", issue, effect, interval);
        if (interval == null)
            return Result("insufficient", $"No finite interval from {ratios.Length} paired blocks. " +
                $"The requested confidence and family size require at least {gate.MinimumBlocksForInterval()} blocks.", effect);
        if (a.Preliminary || b.Preliminary)
            return Result("descriptive", "Preliminary pairs are for sizing. Collect fresh main pairs for a decision.", effect, interval);
        if (options.Ci && !gate.CheckMeasurementQuality)
            return Result("inconclusive", "Measurement quality was not required by the recorded gate.", effect, interval);
        double boundary = SlowdownBoundary(gate);
        if (interval.Lower > boundary)
            return Result("regression", "The entire interval exceeds the practical slowdown threshold.", effect, interval);
        // The same threshold on the log scale, mirrored: 5% slower is a ratio of 1.05, and the matching
        // speedup is 1/1.05. An improvement is reported but gates like no-regression.
        double speedup = 1 / (1 + (double)(gate.ThresholdPercent / 100));
        for (int i = 0; i < 4; i++) speedup = Math.BitDecrement(speedup);
        if (interval.Upper < speedup)
            return Result("improvement", "The entire interval is faster than the practical threshold.", effect, interval);
        if (interval.Upper <= boundary)
            return Result("no-regression", "The interval's upper bound is at or below the practical slowdown threshold.", effect, interval);
        return Result("inconclusive", "The interval includes effects on both sides of the practical slowdown decision.", effect, interval);
    }

    internal static double SlowdownBoundary(Gate gate)
    {
        double boundary = 1 + (double)(gate.ThresholdPercent / 100);
        // Both clock conversions and their ratio round to binary64. Preserve exact threshold ties.
        for (int i = 0; i < 4; i++) boundary = Math.BitIncrement(boundary);
        return boundary;
    }

    internal static void ValidateAssignments(Evidence evidence)
    {
        var pair = evidence.Pairing;
        if (pair == null)
        {
            if (evidence.Sequence.Any(s => s != null)) throw new InvalidDataException("Block assignments are missing their experiment plan.");
            return;
        }
        if (pair.Cases is { } cases)
        {
            cases.Validate();
            if (pair.Suite.HasValue || evidence.Conditions.GetValueOrDefault("case") != (pair.Arm == "baseline" ? cases.Baseline : cases.Candidate))
                throw new InvalidDataException("Recorded case ID does not match the paired case assignment.");
        }
        pair.Gate.Validate();
        if (pair.Suite.HasValue != pair.SuiteCaseCount.HasValue || pair.Suite == Guid.Empty ||
            pair.SuiteCaseCount < 1 || pair.SuiteCaseCount > pair.Gate.FamilySize)
            throw new InvalidDataException("Invalid paired suite identity or family size.");
        string order = pair.Order;
        if (pair.Experiment == Guid.Empty || pair.Arm is not ("baseline" or "candidate") ||
            order.Length is < 1 or > 10000 || order.Length != evidence.Counts.Planned || order.Any(c => c is not ('A' or 'B')))
            throw new InvalidDataException("Invalid paired block schedule.");
        if (pair.Seed < 0 || order != BlockSchedule.Create(order.Length, pair.Seed))
            throw new InvalidDataException("Paired block order does not match the recorded seed.");
        char arm = pair.Arm == "baseline" ? 'A' : 'B';
        for (int i = 0; i < evidence.Sequence.Length; i++)
            if (i >= order.Length || evidence.Sequence[i] != 2 * i + (order[i] == arm ? 1 : 2))
                throw new InvalidDataException($"Launch {i + 1} has an invalid sequence for its randomized block.");
    }
}
