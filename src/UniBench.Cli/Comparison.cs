using System.Text.Json;

namespace UniBench.Cli;

internal sealed record Difference(string Dimension, string? Baseline, string? Candidate, string Disposition);
internal sealed record ArmSummary(string Path, Counts Launches, string Unit, double? Median,
    Dictionary<string, string> Conditions, string[] Warnings);
internal sealed record ComparisonResult(int Schema, string Verdict, string Reason, string Metric, string? CaseId, string Unit,
    ArmSummary Baseline, ArmSummary Candidate, Gate Gate, Guid? Experiment, List<Difference> Differences,
    double? EffectRatio, RatioInterval? Interval)
{
    public double? ChangePercent => 100 * (EffectRatio - 1);
}

internal static class Comparison
{
    internal static async Task<int> Command(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("""
                unibench compare BASELINE.json CANDIDATE.json [--ci] [--json | --md]
                unibench compare --baseline-player A --candidate-player B (--startup | --case ID | --filter GLOB | --all)
                  [--blocks 12] [--seed N] [--threshold-percent 5] [--confidence 0.95]
                  [--family-size N] [--allow-change NAME[,NAME...]] [--interval sign|wilcoxon] [--headless] [--timeout 60] [--cooldown-ms 0]
                  [--batches N] [--target-ms N] [--warmup-ms N] [--warmup-batches N]
                  [--frames N] [--warmup-frames N] [--operations N] [--out DIR] [--ci] [--json | --md]

                Live collection writes baseline/run.json, candidate/run.json and comparison.json.
                Replay uses the recorded gate. Independently collected runs without block assignments are descriptive.
                Repeat --case and --filter to select a suite. Suites write baseline/suite.json and candidate/suite.json.
                Family size defaults to the selected case count.
                --interval wilcoxon uses the Hodges–Lehmann estimate and Wilcoxon signed-rank interval,
                  which assume symmetric log ratios and are narrower than the default sign interval.
                Allowed changes: backend, burst, unity, il2cppCompilerConfiguration, il2cppCodeGeneration,
                  managedStrippingLevel, incrementalGc, burstSafetyChecks.
                CI exit codes: 0 within threshold, 1 invalid/incompatible/incomplete, 2 regression, 3 undecided.
                """);
            return 0;
        }
        var options = ComparisonOptions.Parse(args);
        string baseline, candidate;
        try
        {
            (baseline, candidate) = options.Files.Count == 2 ? (options.Files[0], options.Files[1]) : await Collect(options);
        }
        catch (OperationCanceledException)
        {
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
        else if (options.Markdown) Markdown.Compare(result);
        else Print(result);
        return ExitCode(result.Verdict, options.Ci);
    }

    private static int ExitCode(string verdict, bool ci) => verdict switch
    {
        "invalid" or "incompatible" or "incomplete" => 1,
        "regression" when ci => 2,
        "descriptive" or "insufficient" or "inconclusive" when ci => 3,
        _ => 0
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
        var suite = new { schema = 1, type = "suite-comparison", verdict, gate, baseline = Path.GetFullPath(baseline),
            candidate = Path.GetFullPath(candidate), cases };
        if (output != null) Program.Save(output, suite);
        if (options.Json) Console.WriteLine(JsonSerializer.Serialize(suite, Program.Json));
        else if (options.Markdown) Markdown.CompareSuite(cases, gate, verdict, paired);
        else
        {
            foreach (var item in cases)
                if (item.Comparison != null) Print(item.Comparison);
                else Console.WriteLine($"{item.CaseId}: {item.Error}");
            Console.WriteLine($"Suite: {verdict} ({cases.Count} cases, family size {gate.FamilySize})");
        }
        return ExitCode(verdict, options.Ci);
    }

    private static async Task<(string, string)> Collect(ComparisonOptions options)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try { return await PairedCollection.Collect(options, cancel.Token); }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static ComparisonResult Analyze(Evidence a, Evidence b, ComparisonOptions options, int caseCount)
    {
        ValidateAssignments(a);
        ValidateAssignments(b);
        var pair = a.Pairing != null && a.Pairing.Experiment == b.Pairing?.Experiment ? a.Pairing : null;
        if (pair != null && (pair.Arm != "baseline" || b.Pairing != (pair with { Arm = "candidate" })))
            throw new InvalidDataException("Pairing plans or baseline/candidate roles do not match.");
        var gate = options.ResolveGate(pair?.Gate, caseCount);

        ArmSummary Summary(Evidence e) => new(e.Path, e.Counts, e.Unit, e.Values.Length == 0 ? null : Steady.Median(e.Values),
            e.Conditions, e.Warnings);
        var baseline = Summary(a);
        var candidate = Summary(b);
        List<Difference> differences = [];
        ComparisonResult Result(string verdict, string reason, double? ratio = null, RatioInterval? interval = null) =>
            new(1, verdict, reason, a.Conditions["metric"], a.Conditions.GetValueOrDefault("case"), a.Unit,
                baseline, candidate, gate, pair?.Experiment, differences, ratio, interval);
        if (!a.Counts.Complete || !b.Counts.Complete)
            return Result("incomplete", "One or both runs contain failed or missing launches.");

        var allowed = gate.AllowChange.Split(',');
        foreach (string key in a.Conditions.Keys.Union(b.Conditions.Keys).Order(StringComparer.Ordinal))
        {
            string? left = a.Conditions.GetValueOrDefault(key), right = b.Conditions.GetValueOrDefault(key);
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

        var ratios = a.Values.Zip(b.Values, (x, y) => y / x).Order().ToArray();
        double effect;
        RatioInterval? interval;
        if (gate.Method == "wilcoxon")
            (effect, interval) = PairedStatistics.Wilcoxon(ratios.Select(r => Math.Log(r)).ToArray(), gate);
        else
        {
            effect = Math.Exp(Steady.Median(ratios.Select(r => Math.Log(r)).ToArray()));
            interval = PairedStatistics.Interval(ratios, gate);
        }
        if (interval == null)
            return Result("insufficient", "Too few independent blocks for a finite interval at the requested confidence.", effect);
        double boundary = 1 + (double)(gate.ThresholdPercent / 100);
        // Both clock conversions and their ratio round to binary64. Preserve exact threshold ties.
        for (int i = 0; i < 4; i++) boundary = Math.BitIncrement(boundary);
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

    private static void ValidateAssignments(Evidence evidence)
    {
        var pair = evidence.Pairing;
        if (pair == null)
        {
            if (evidence.Sequence.Any(s => s != null)) throw new InvalidDataException("Block assignments are missing their experiment plan.");
            return;
        }
        pair.Gate.Validate();
        if (pair.Suite.HasValue != pair.SuiteCaseCount.HasValue || pair.Suite == Guid.Empty ||
            pair.SuiteCaseCount < 1 || pair.SuiteCaseCount > pair.Gate.FamilySize)
            throw new InvalidDataException("Invalid paired suite identity or family size.");
        string order = pair.Order;
        if (pair.Experiment == Guid.Empty || pair.Arm is not ("baseline" or "candidate") ||
            order.Length is < 1 or > 10000 || order.Length != evidence.Counts.Planned || order.Any(c => c is not ('A' or 'B')))
            throw new InvalidDataException("Invalid paired block schedule.");
        char arm = pair.Arm == "baseline" ? 'A' : 'B';
        for (int i = 0; i < evidence.Sequence.Length; i++)
            if (i >= order.Length || evidence.Sequence[i] != 2 * i + (order[i] == arm ? 1 : 2))
                throw new InvalidDataException($"Launch {i + 1} has an invalid sequence for its randomized block.");
    }

    private static void Print(ComparisonResult r)
    {
        Console.WriteLine(r.CaseId ?? r.Metric);
        void Arm(string name, ArmSummary arm)
        {
            var c = arm.Launches;
            string timing = arm.Median is not null ? ", median " + Markdown.Display(arm, r) : "";
            Console.WriteLine($"{name}: {c.Failed}/{c.Attempted} attempted launches failed ({c.Planned} planned){timing}");
            foreach (string warning in arm.Warnings) Console.WriteLine($"  {warning}");
        }
        Arm("Baseline", r.Baseline);
        Arm("Candidate", r.Candidate);
        foreach (var d in r.Differences)
            Console.WriteLine($"{d.Dimension}: {d.Baseline} → {d.Candidate} ({d.Disposition})");
        if (r.EffectRatio is double ratio)
            Console.WriteLine(FormattableString.Invariant($"Candidate / baseline: {ratio:F4}× ({r.ChangePercent:+0.00;-0.00;0.00}%)"));
        if (r.Interval is { } interval)
            Console.WriteLine(FormattableString.Invariant($"Ratio interval [{interval.Lower:F4}, {interval.Upper:F4}], {interval.Method} coverage {interval.Coverage:P2} (requested {r.Gate.Confidence:P2}, family size {r.Gate.FamilySize})"));
        Console.WriteLine(FormattableString.Invariant($"{r.Verdict} at {r.Gate.ThresholdPercent}% slowdown. {r.Reason}"));
    }
}
