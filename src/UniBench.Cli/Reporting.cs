using System.Globalization;
using System.Text;
using System.Text.Json;
using WorkFields = (string, string, string, string, int, string, string, string);

namespace UniBench.Cli;

// Human-readable durations. Values stay in nanoseconds everywhere else; only display picks a unit.
internal readonly record struct TimeUnit(double Scale, string Suffix, string Name)
{
    internal static readonly TimeUnit[] All =
    [
        new(1, "ns", "Nanosecond"), new(1e3, "µs", "Microsecond"), new(1e6, "ms", "Millisecond"), new(1e9, "s", "Second")
    ];

    // The largest unit in which the smallest positive value is at least 1, so a group of related values
    // such as a median and its range shares one unit.
    internal static TimeUnit For(IEnumerable<double> nanoseconds)
    {
        double min = nanoseconds.Where(v => v > 0 && double.IsFinite(v)).DefaultIfEmpty(0).Min();
        return All.Last(u => u.Scale == 1 || min >= u.Scale);
    }

    internal static TimeUnit For(params double[] nanoseconds) => For((IEnumerable<double>)nanoseconds);

    internal string Value(double nanoseconds) => (nanoseconds / Scale).ToString("F3", CultureInfo.InvariantCulture);
    internal string Format(double nanoseconds) => Value(nanoseconds) + " " + Suffix;

    internal static string Duration(double nanoseconds) => For(nanoseconds).Format(nanoseconds);
}

// BenchmarkDotNet-style Markdown: an environment block, then one table row per run, then a legend.
internal static class Markdown
{
    private static readonly StringComparer CaseOrder = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.NumericOrdering);

    private sealed record Row(Dictionary<string, string> Environment, string Case, string Parameters, string Kind,
        string Scope, string Per, double Median, double Min, double Max, int Launches, string Samples, string Flags,
        string Group = "", bool Baseline = false, string? ResultKey = "", double[]? AllocationSamples = null, string? TrackedMemoryDelta = null,
        string? NativeCode = null, double[]? Values = null, PlayerInfo? Player = null, DateTimeOffset Started = default, string Tool = "",
        CaseInfo? Definition = null, CliIdentity? Collector = null, bool ProfilerEnabled = false, int JobWorkers = 0, string Profile = "")
    {
        internal double? Allocated => AllocationSamples == null ? null : Steady.Median(AllocationSamples);

        // Rows compare with the baseline of the same group, parameters and environment.
        internal (string GroupKey, WorkFields? Work) WorkKey => (GroupKey, Definition?.WorkKey);
        internal ((string, WorkFields?) Work, bool Profiler, int Workers, string Profile) Key => (WorkKey, ProfilerEnabled, JobWorkers, Profile);
        internal string GroupKey { get; } = Group + "\n" + Parameters + "\n" + string.Join("\n", Environment.OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    // Results for other tools, one entry per run, with every time in nanoseconds so values stay comparable
    // from one commit to the next. "github" is the customSmallerIsBetter input of github-action-benchmark.
    // "unity" is the PerformanceTestResults.json of Unity's Performance Testing package, for its report
    // window and the dashboards that read it.
    internal static int Export(IEnumerable<(string Path, JsonElement Root)> runs, string format)
    {
        var rows = runs.Select(run => ForRun(run.Path, () => Load(run.Path, run.Root))).ToList();
        if (rows.Count == 0) throw new InvalidDataException("No runs to export.");
        var duplicate = rows.GroupBy(r => r.Case).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InvalidDataException($"{duplicate.Key} appears in several runs. Export one run of each case, so every name has one value.");
        var differing = rows[0].Environment.Keys.Where(k => rows.Select(r => r.Environment.GetValueOrDefault(k, "")).Distinct().Count() > 1).ToList();
        if (differing.Count > 0)
            throw new InvalidDataException($"The runs differ in {string.Join(", ", differing)}. Export the runs of one player and machine together.");
        string Unit(Row r) => r.Per.Length == 0 ? "ns" : "ns" + r.Per;
        string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        object document;
        if (format == "github")
        {
            var entries = new List<object>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            string MetricName(string name) => names.Add(name) ? name :
                throw new InvalidDataException($"Duplicate GitHub metric name '{name}'. Time and allocation metrics must have distinct names.");
            foreach (var r in rows)
            {
                string extra = $"{r.Launches} {(r.Launches == 1 ? "launch" : "launches")} of {r.Samples}" + (r.Flags.Length > 0 ? " " + r.Flags : "");
                entries.Add(new { name = MetricName(r.Case), unit = Unit(r), value = r.Median, range = $"{Number(r.Min)} to {Number(r.Max)}", extra });
                if (r.Allocated is double bytes)
                    entries.Add(new { name = MetricName(r.Case + " allocated"), unit = "B" + r.Per, value = bytes, range = "", extra = $"allocation samples: {r.AllocationSamples!.Length}" });
            }
            document = entries;
        }
        else
        {
            var first = rows[0];
            var player = first.Player!;
            static object Group(string name, int unit, double[] samples)
            {
                double sum = samples.Sum(), mean = sum / samples.Length;
                return new
                {
                    Name = name, Unit = unit, IncreaseIsBetter = false, Samples = samples, Min = samples.Min(), Max = samples.Max(),
                    Median = Steady.Median(samples), Average = mean,
                    StandardDeviation = Math.Sqrt(samples.Sum(v => (v - mean) * (v - mean)) / samples.Length),
                    Sum = sum
                };
            }
            document = new
            {
                TestSuite = "UniBench",
                Date = rows.Min(r => r.Started).ToUnixTimeMilliseconds(),
                Player = new
                {
                    Development = player.Development, ScreenWidth = 0, ScreenHeight = 0, ScreenRefreshRate = 0, Fullscreen = false, Vsync = 0,
                    AntiAliasing = 0, Batchmode = first.Environment["Headless"] == "yes", RenderThreadingMode = "", MtRendering = false,
                    GraphicsJobs = false, GpuSkinning = false, Platform = player.Platform, ColorSpace = "", AnisotropicFiltering = "",
                    BlendWeights = "", GraphicsApi = "", ScriptingBackend = player.Backend switch { "il2cpp" => "IL2CPP", "mono" => "Mono2x", _ => "CoreCLR" },
                    AndroidTargetSdkVersion = "", AndroidBuildSystem = "",
                    BuildTarget = player.Platform switch
                    {
                        "IPhonePlayer" => "iOS", "OSXPlayer" => "StandaloneOSX", "WindowsPlayer" => "StandaloneWindows64",
                        "OSXEditor" or "WindowsEditor" => first.Environment["Editor build target"], _ => ""
                    },
                    StereoRenderingPath = ""
                },
                Hardware = new
                {
                    OperatingSystem = first.Environment["Host OS"], DeviceModel = first.Environment["Device model"], DeviceName = "", ProcessorType = player.Cpu,
                    ProcessorCount = 0, GraphicsDeviceName = "", SystemMemorySizeMB = 0
                },
                Editor = new { Version = player.Unity, Branch = "", Changeset = "", Date = 0 },
                Dependencies = new[] { "com.akeit0.unibench@" + first.Tool.Split('+')[0] },
                Results = rows.Select(r =>
                {
                    // Times per unit of work in nanoseconds (SampleUnit.Nanosecond), one sample per launch.
                    var groups = new List<object> { Group("Time" + (r.Per.Length > 0 ? " per " + r.Per[1..] : ""), 0, r.Values!) };
                    if (r.AllocationSamples is { } allocations) groups.Add(Group("Allocated per " + r.Per[1..], 4, allocations));
                    int dot = r.Group.Length > 0 && r.Case.StartsWith(r.Group + ".", StringComparison.Ordinal) ? r.Group.Length : -1;
                    string method = dot < 0 ? r.Case : r.Case[(dot + 1)..].Split('(')[0];
                    return new
                    {
                        Name = r.Case, ClassName = r.Group.Length > 0 ? r.Group : r.Case, MethodName = method, Version = "1",
                        Categories = new[] { "UniBench", r.Kind }, SampleGroups = groups
                    };
                }).ToList()
            };
        }
        Console.WriteLine(JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    internal static int Report(IEnumerable<(string Path, JsonElement Root)> runs)
    {
        // Rows of one group sit together, parameters in numeric order and the baseline first, as in
        // BenchmarkDotNet. The sort is stable, so the same case from several runs keeps the given order.
        var rows = runs.Select(run =>
            {
                var row = ForRun(run.Path, () => Load(run.Path, run.Root));
                return SavedReports.IsPreliminary(run.Root) ? row with { Flags = (row.Flags + " [preliminary]").Trim() } : row;
            })
            .OrderBy(r => r.Group.Length > 0 ? r.Group : r.Case, CaseOrder)
            .ThenBy(r => r.Parameters, CaseOrder)
            .ThenBy(r => r.Baseline ? 0 : 1)
            .ThenBy(r => r.Case, CaseOrder).ThenBy(r => r.Case, StringComparer.Ordinal)
            .ToList();
        if (rows.Count == 0) return 0; // An automatic suite may have stopped every case in its pilot.
        var baselines = rows.Where(r => r.Group.Length > 0 && r.Baseline).GroupBy(r => r.Key)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null);
        var baselineWork = rows.Where(r => r.Baseline).Select(r => r.WorkKey).ToHashSet();
        var baselineSettings = baselines.Keys.Select(k => (k.Work, k.Profiler, k.Workers)).ToHashSet();
        var baselineGroups = baselineWork.Select(k => k.GroupKey).ToHashSet();
        Row? BaselineOf(Row r) => baselines.GetValueOrDefault(r.Key);
        // A group compares implementations of the same work, so a different final result is suspect.
        rows = rows.Select(r =>
        {
            if (!baselines.TryGetValue(r.Key, out var b))
            {
                if (baselineSettings.Contains((r.WorkKey, r.ProfilerEnabled, r.JobWorkers))) return r with { Flags = (r.Flags + " [measurement profile differs from baseline]").Trim() };
                if (baselineWork.Contains(r.WorkKey)) return r with { Flags = (r.Flags + " [profiler or job worker settings differ from baseline]").Trim() };
                return baselineGroups.Contains(r.GroupKey) ? r with { Flags = (r.Flags + " [workload definition differs from baseline]").Trim() } : r;
            }
            if (b == null) return r with { Flags = (r.Flags + " [multiple matching baselines]").Trim() };
            if (r.ResultKey == null) return r;
            if (b.ResultKey == null) return r with { Flags = (r.Flags + " [baseline result varies between launches]").Trim() };
            return Batch.ResultsDiffer(r.Definition?.validationRule ?? "", r.ResultKey, b.ResultKey)
                ? r with { Flags = (r.Flags + " [result differs from baseline]").Trim() } : r;
        }).ToList();
        // The native linker can fold implementations that compile to identical machine code into one function.
        // Cases of a group whose work runs the same function measure the same code, whatever their names say.
        var foldedNames = rows.Where(r => r.Group.Length > 0 && r.NativeCode?.StartsWith("il2cpp:", StringComparison.Ordinal) == true)
            .GroupBy(r => (r.GroupKey, r.NativeCode))
            .Select(g => (g.Key, Cases: g.Select(r => r.Case).Distinct().ToArray()))
            .Where(g => g.Cases.Length > 1).ToDictionary(g => g.Key, g => g.Cases);
        rows = rows.Select(r => foldedNames.TryGetValue((r.GroupKey, r.NativeCode), out var names)
            ? r with { Flags = (r.Flags + $" [same native code as {string.Join(", ", names.Where(id => id != r.Case))}]").Trim() }
            : r).ToList();
        bool ratios = rows.Any(r => BaselineOf(r) != null);
        var environment = rows[0].Environment.Keys;
        var shared = environment.Where(key => rows.Select(r => r.Environment.GetValueOrDefault(key, "")).Distinct().Count() == 1).ToList();
        var varying = environment.Except(shared).ToList();

        var output = new StringBuilder();
        output.AppendLine("```");
        output.AppendLine($"UniBench {Program.Version}");
        foreach (var collector in rows.Select(r => r.Collector == null ? r.Tool : $"{r.Tool} ({r.Collector.Worktree}, module {r.Collector.ModuleId})").Distinct())
            output.AppendLine($"Collector: {collector}");
        foreach (string key in shared)
            if (rows[0].Environment.GetValueOrDefault(key, "") is { Length: > 0 } value) output.AppendLine($"{key}: {value}");
        output.AppendLine("```");
        output.AppendLine();

        bool flags = rows.Any(r => r.Flags.Length > 0);
        List<(string Header, bool Right, Func<Row, string> Cell)> columns =
        [
            ("Case", false, r => r.Case),
            ("Parameters", false, r => r.Parameters),
        ];
        foreach (string key in varying) columns.Add((key, false, r => r.Environment.GetValueOrDefault(key, "")));
        columns.AddRange(new (string, bool, Func<Row, string>)[]
        {
            ("Kind", false, r => r.Kind),
            ("Scope", false, r => r.Scope),
            ("Median", true, r => TimeUnit.For(r.Min, r.Median, r.Max).Format(r.Median) + r.Per),
            ("Min", true, r => TimeUnit.For(r.Min, r.Median, r.Max).Format(r.Min)),
            ("Max", true, r => TimeUnit.For(r.Min, r.Median, r.Max).Format(r.Max)),
            ("Launches", true, r => r.Launches.ToString(CultureInfo.InvariantCulture)),
            ("Samples", true, r => r.Samples),
        });
        if (ratios)
            columns.Add(("Ratio", true, r => BaselineOf(r) is { } b && b.Median > 0
                ? (r.Median / b.Median).ToString(r.Median / b.Median >= 10 ? "0.0" : "0.00", CultureInfo.InvariantCulture) : ""));
        bool allocations = rows.Any(r => r.Allocated != null);
        if (allocations) columns.Add(("Allocated", true, r => r.Allocated is double a ? Steady.Bytes(a) + r.Per : "-"));
        bool trackedMemory = rows.Any(r => r.TrackedMemoryDelta != null);
        if (trackedMemory) columns.Add(("Unity tracked memory delta", true, r => r.TrackedMemoryDelta ?? "-"));
        if (flags) columns.Add(("Flags", false, r => r.Flags));

        var cells = rows.Select(r => columns.Select(c => Escape(c.Cell(r))).ToArray()).ToList();
        int[] widths = columns.Select((c, i) => cells.Select(row => row[i].Length).Append(c.Header.Length).Max()).ToArray();
        string Line(IEnumerable<string> values) =>
            "| " + string.Join(" | ", values.Select((v, i) => columns[i].Right ? v.PadLeft(widths[i]) : v.PadRight(widths[i]))) + " |";
        output.AppendLine(Line(columns.Select(c => c.Header)));
        output.AppendLine("|" + string.Join("|", columns.Select((c, i) => new string('-', widths[i] + 1) + (c.Right ? ":" : "-"))) + "|");
        foreach (var row in cells) output.AppendLine(Line(row));

        output.AppendLine();
        output.AppendLine("  Median   : Median of the launch medians. Each launch is one fresh player process");
        output.AppendLine("  Min, Max : Smallest and largest launch median");
        output.AppendLine("  Samples  : Measured batches or frames per launch, or the operations each launch median uses");
        output.AppendLine("  Scope    : Gated phase of a frame case, or First or Warm operations");
        if (ratios) output.AppendLine("  Ratio    : Median divided by the median of the group's baseline with the same workload definition, measurement profile, launch timing, profiler and worker settings");
        if (allocations)
            output.AppendLine("  Allocated: Managed bytes allocated per unit. CoreCLR counts the measuring thread, median of launches. Mono and\n" +
                "             IL2CPP count every thread in an allocation player (run --allocations). - where neither counted");
        if (trackedMemory)
            output.AppendLine("  Unity tracked memory delta: Median net change in process-wide tracked bytes per measured allocation-player batch");
        if (rows.Any(r => r.Player?.IsEditor == true))
            output.AppendLine("  Unity Editor: run --in-editor measured each case once, one after another, in one batch-mode Editor process.\n" +
                "             Allocated counts every Editor thread. Compare these rows only with other Editor runs");
        var used = rows.Select(r => TimeUnit.For(r.Min, r.Median, r.Max)).Distinct().OrderBy(u => u.Scale);
        foreach (var unit in used)
            output.AppendLine(FormattableString.Invariant($"  1 {unit.Suffix,-6} : 1 {unit.Name} ({unit.Scale / 1e9:0.#########} sec)"));
        Console.Write(output.ToString());
        return 0;
    }

    // Evidence stores startup in ms and steady-state cases in ns per unit, for example "ns/chunk".
    // Both arms of a comparison share one display unit.
    internal static string Display(ArmSummary arm, ComparisonResult r)
    {
        if (arm.Median is not double value) return "—";
        static double? Ns(ArmSummary a) => a.Median is double m ? (a.Unit == "ms" ? m * 1e6 : a.Unit.StartsWith("ns", StringComparison.Ordinal) ? m : null) : null;
        if (Ns(arm) is not double ns) return $"{value.ToString(CultureInfo.InvariantCulture)} {arm.Unit}";
        var unit = TimeUnit.For(new[] { Ns(r.Baseline), Ns(r.Candidate) }.OfType<double>());
        return unit.Format(ns) + (arm.Unit.StartsWith("ns", StringComparison.Ordinal) ? arm.Unit[2..] : "");
    }

    internal static int Compare(ComparisonResult r)
    {
        var output = new StringBuilder();
        output.AppendLine("```");
        output.AppendLine($"UniBench {Program.Version}");
        foreach (var (key, label) in new[] { ("hostOs", "Host OS"), ("deviceModel", "Device model"), ("hostArchitecture", "Host architecture"), ("cpu", "CPU"),
            ("affinity", "CPU affinity"), ("jobWorkers", "Job workers"), ("unity", "Unity"), ("backend", "Backend"), ("headless", "Headless") })
            if (r.Baseline.Conditions.GetValueOrDefault(key) is { Length: > 0 } value && value == r.Candidate.Conditions.GetValueOrDefault(key))
                output.AppendLine($"{label}: {value switch { "True" or "true" => "yes", "False" or "false" => "no", _ => value }}");
        output.AppendLine($"Gate: {r.Gate.ThresholdPercent.ToString(CultureInfo.InvariantCulture)}% slowdown, " +
            $"{(r.Gate.Confidence * 100).ToString("0.##", CultureInfo.InvariantCulture)}% confidence, family size {r.Gate.FamilySize}" +
            (r.Gate.AllowChange.Length > 0 ? $", allowed changes {r.Gate.AllowChange}" : ""));
        output.AppendLine("```");
        output.AppendLine();
        string Arm(ArmSummary a) => Display(a, r);
        string ratio = r.EffectRatio is double e ? e.ToString("F4", CultureInfo.InvariantCulture) + "×" : "—";
        string change = r.ChangePercent is double c ? c.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%" : "—";
        string interval = r.Interval is { } i
            ? $"[{i.Lower.ToString("F4", CultureInfo.InvariantCulture)}, {i.Upper.ToString("F4", CultureInfo.InvariantCulture)}]" : "—";
        string[] headers = ["Case", "Baseline", "Candidate", "Ratio", "Change", "Interval", "Verdict"];
        bool[] right = [false, true, true, true, true, false, false];
        string[] cells = [r.Label, Arm(r.Baseline), Arm(r.Candidate), ratio, change, interval, r.Verdict];
        cells = cells.Select(Escape).ToArray();
        int[] widths = headers.Select((h, k) => Math.Max(h.Length, cells[k].Length)).ToArray();
        string Line(string[] values) => "| " + string.Join(" | ", values.Select((v, k) => right[k] ? v.PadLeft(widths[k]) : v.PadRight(widths[k]))) + " |";
        output.AppendLine(Line(headers));
        output.AppendLine("|" + string.Join("|", widths.Select((w, k) => new string('-', w + 1) + (right[k] ? ":" : "-"))) + "|");
        output.AppendLine(Line(cells));
        output.AppendLine();
        output.AppendLine(r.Reason);
        if (r.PairChanges is { } changes) output.AppendLine(changes.Describe());
        if (r.Interval is { } covered)
            output.AppendLine(FormattableString.Invariant(
                $"Interval coverage at least {covered.Coverage:P2} under balanced assignment (requested {r.Gate.Confidence:P2}, family size {r.Gate.FamilySize})."));
        foreach (var d in r.Differences)
            output.AppendLine($"- {d.Dimension}: {d.Baseline} → {d.Candidate} ({d.Disposition})");
        if (LayoutNote(r) is { } note) output.AppendLine("- " + note);
        foreach (string caveat in r.Stability?.Caveats ?? []) output.AppendLine("- Caveat: " + caveat);
        foreach (var (name, arm) in new[] { ("Baseline", r.Baseline), ("Candidate", r.Candidate) })
        {
            output.AppendLine($"- {name}: {arm.Launches.Failed}/{arm.Launches.Attempted} attempted launches failed ({arm.Launches.Planned} planned)");
            foreach (string warning in arm.Warnings) output.AppendLine($"  - {warning}");
        }
        output.AppendLine();
        output.AppendLine("  Baseline, Candidate : Median of the launch medians");
        output.AppendLine(ComparisonLegend(r.Experiment.HasValue));
        if (r.Timeline is { } timeline) output.AppendLine(timeline.Format(r.Unit));
        Console.Write(output.ToString());
        return 0;
    }

    // Separately built IL2CPP players place the same machine code at different addresses, and the placement
    // stays fixed for every launch of a build. Randomized pairs balance drift between launches, not layout.
    internal static string? LayoutNote(ComparisonResult r) =>
        r.Differences.Any(d => d.Dimension == "buildGuid") && r.Baseline.Conditions.GetValueOrDefault("backend") == "il2cpp" &&
        r.Metric != Program.StartupMetric
            ? "The two IL2CPP players were built separately, so the same machine code can sit at different addresses. " +
              "Layout alone can move a small loop by several percent in either direction, and randomized pairs do not remove it. " +
              "unibench codegen shows where each build placed a method's loops."
            : null;

    private static string ComparisonLegend(bool paired) => paired
        ? "The ratio is the median of the paired log ratios, transformed back to a ratio. The interval bounds a common multiplier under balanced AB/BA assignment, assuming no carryover."
        : "The ratio is the candidate median divided by the baseline median.";

    internal static void CompareSuite(IEnumerable<SuiteCaseResult> cases, Gate gate, string verdict, bool paired)
    {
        Console.WriteLine(FormattableString.Invariant($"Suite verdict **{verdict}** (family size {gate.FamilySize}, family confidence {100 * gate.Confidence:0.##}%, slowdown threshold {gate.ThresholdPercent}%)"));
        Console.WriteLine();
        Console.WriteLine("| Case | Baseline | Candidate | Ratio | Adjusted ratio interval | Verdict |");
        Console.WriteLine("|---|---:|---:|---:|---:|---|");
        foreach (var item in cases)
        {
            var r = item.Comparison;
            string ratio = r?.EffectRatio is double e ? FormattableString.Invariant($"{e:F4}×") : "—";
            string interval = r?.Interval is { } i ? FormattableString.Invariant($"[{i.Lower:F4}, {i.Upper:F4}]") : "—";
            Console.WriteLine($"| {Escape(item.CaseId)} | {(r == null ? "—" : Display(r.Baseline, r))} | {(r == null ? "—" : Display(r.Candidate, r))} | {ratio} | {interval} | {item.Verdict} |");
        }
        Console.WriteLine();
        foreach (var item in cases)
        {
            if (item.Error != null) Console.WriteLine($"- {item.CaseId}: {item.Error}");
            if (item.Comparison is not { } r) continue;
            if (r.Timeline is { } timeline)
            {
                Console.WriteLine($"\n**{Escape(item.CaseId)}**");
                Console.WriteLine(timeline.Format(r.Unit));
            }
            if (r.PairChanges is { } changes) Console.WriteLine($"- {item.CaseId}: {changes.Describe()}");
            foreach (string caveat in r.Stability?.Caveats ?? []) Console.WriteLine($"- {item.CaseId}: Caveat: {caveat}");
            if (r.Interval == null || r.Verdict is "descriptive" or "inconclusive")
                Console.WriteLine($"- {item.CaseId}: {r.Reason}");
            foreach (var d in r.Differences)
                Console.WriteLine($"- {item.CaseId}: {d.Dimension} {d.Baseline} → {d.Candidate} ({d.Disposition})");
            foreach (var warning in r.Baseline.Warnings) Console.WriteLine($"- {item.CaseId} baseline: {warning}");
            foreach (var warning in r.Candidate.Warnings) Console.WriteLine($"- {item.CaseId} candidate: {warning}");
        }
        if (cases.Select(c => c.Comparison).OfType<ComparisonResult>().Select(LayoutNote).FirstOrDefault(n => n != null) is { } note)
            Console.WriteLine("- " + note);
        Console.WriteLine(ComparisonLegend(paired));
    }

    // The kind of evidence in a run file, or a clear error for any other JSON.
    internal static string Metric(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("metric", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString()! : throw new InvalidDataException("Not a UniBench run file: it has no metric.");

    // Name the file when a run cannot be summarized, since a report can cover several.
    internal static T ForRun<T>(string path, Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"{path}: {e.Message}", e);
        }
    }

    internal static string Escape(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);

    private static Row Load(string path, JsonElement root)
    {
        if (Steady.IsMetric(Metric(root)))
        {
            var run = root.Deserialize<SteadyRun>(Program.Json)!;
            var launches = Steady.Observations(run).ToArray();
            var first = launches[0];
            var medians = launches.Select(l => l.Median).ToArray();
            string samples = first.Case.kind switch
            {
                "frame" => $"{run.Profile.frames} frames",
                // A First case's median uses only the first, cold operation of each launch.
                "operation" when first.Case.scope == "First" => $"1 of {run.Profile.operations} operations",
                "operation" => $"{run.Profile.operations - 1} of {run.Profile.operations} operations",
                _ => $"{run.Profile.measuredBatches} batches"
            };
            // Each distinct flag once, with how many launches raised it.
            string flags = string.Join(" ", launches
                .SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l.Flags, @"\[[^\]]*\]").Select(m => m.Value).Distinct())
                .GroupBy(f => f).Select(g => g.Count() == launches.Length ? g.Key : $"{g.Key} ×{g.Count()}"));
            string? result = "";
            if (first.Case.kind == "batch" && first.Case.group.Length > 0 && !first.Case.validationRule.StartsWith("rule:", StringComparison.Ordinal))
            {
                var keys = run.Trials.Select(t => ((BatchResponse)t.Data!).measured[^1].ResultKey).Distinct().Take(2).ToArray();
                result = keys.Length == 1 ? keys[0] : null;
                if (result == null) flags += " [result varies between launches]";
            }
            return new(Environment(run.HostOs, run.HostArchitecture, first.Player, run.Headless, run.Affinity, run.TimeoutSeconds, run.CooldownMs, run.DeviceModel, run.EditorBuildTarget), run.CaseId, first.Case.parameters,
                first.Case.kind, first.Case.kind == "batch" ? "" : first.Case.scope, "/" + first.Case.unit,
                Steady.Median(medians), medians.Min(), medians.Max(), run.Launches, samples, flags.Trim(),
                first.Case.group ?? "", first.Case.baseline, result, Steady.AllocationSamples(run, launches), Steady.TrackedMemoryDelta(run),
                first.Case.nativeCode, medians, first.Player, run.StartedUtc, run.Tool, first.Case, run.Collector,
                run.Trials[0].Data!.profilerEnabled, run.Trials[0].Data!.jobWorkers, JsonSerializer.Serialize(ProfileOptions.MeasuredFields(run.Profile, first.Case.kind)));
        }
        var startup = root.Deserialize<Run>(Program.Json) ?? throw new InvalidDataException("Empty run: " + path);
        double[] launchesNs = Program.StartupObservations(startup).Select(ms => ms * 1e6).ToArray();
        return new(Environment(startup.HostOs, startup.HostArchitecture, startup.Trials[0].Player!, startup.Headless, startup.Affinity, startup.TimeoutSeconds, startup.CooldownMs), "startup", "",
            "startup", "", "", Steady.Median(launchesNs), launchesNs.Min(), launchesNs.Max(), startup.Launches, "1 launch", "",
            Values: launchesNs, Player: startup.Trials[0].Player, Started: startup.StartedUtc, Tool: startup.Tool, Collector: startup.Collector);
    }

    // "sha256:" and the first 12 hex digits identify a change set in a table. The full hash stays in the evidence.
    private static string ShortHash(string hash) => hash.StartsWith("sha256:", StringComparison.Ordinal) && hash.Length > 19 ? hash[..19] : hash;

    private static Dictionary<string, string> Environment(string os, string arch, PlayerInfo player, bool headless, string affinity,
        int timeout, int cooldown, string? deviceModel = null, string? editorBuildTarget = null) => new(Evidence.LaunchTiming(timeout, cooldown))
    {
        ["Editor build target"] = editorBuildTarget ?? "", ["Device model"] = deviceModel ?? "", ["Host OS"] = os, ["Host architecture"] = arch, ["CPU"] = player.Cpu, ["Affinity"] = affinity, ["Unity"] = player.Unity,
        ["Build GUID"] = player.BuildGuid, ["Backend"] = player.Backend, ["Burst"] = player.Burst, ["Headless"] = headless ? "yes" : "no",
        ["Player"] = player.IsEditor ? "editor" : player.Development ? "development" : "release", ["C# optimizations"] = player.Scripts == "release" ? "on" : "off",
        ["Benchmark source"] = player.Provenance is { BenchmarkWorktree.Length: > 0 } p
            ? $"{p.BenchmarkCommit} ({p.BenchmarkWorktree}{(p.BenchmarkChanges.Length > 0 ? ", changes " + ShortHash(p.BenchmarkChanges) : "")})".TrimStart() : "",
        ["Local packages"] = player.Provenance?.PackageSources ?? "",
        ["Builder CLI module"] = player.Provenance?.BuilderModuleId ?? "",
        ["IL2CPP compiler"] = player.BuildSettings.Il2cppCompilerConfiguration,
        ["IL2CPP code generation"] = player.BuildSettings.Il2cppCodeGeneration,
        ["Managed code variant"] = player.BuildSettings.ManagedCodeVariant,
        ["Managed stripping"] = player.BuildSettings.ManagedStrippingLevel,
        ["Incremental GC"] = player.BuildSettings.IncrementalGc,
        ["Burst safety checks"] = player.BuildSettings.BurstSafetyChecks
    };
}
