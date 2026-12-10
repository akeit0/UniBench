using System.Globalization;
using System.Text;
using System.Text.Json;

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
    private sealed record Row(Dictionary<string, string> Environment, string Case, string Parameters, string Kind,
        string Scope, string Per, double Median, double Min, double Max, int Launches, string Samples, string Flags,
        string Group = "", bool Baseline = false, string? Result = null, double? Allocated = null, string? TrackedMemoryDelta = null)
    {
        // Rows compare with the baseline of the same group, parameters and environment.
        internal string Key => Group + "\n" + Parameters + "\n" + string.Join("\n", Environment.OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    internal static int Report(IEnumerable<(string Path, JsonElement Root)> runs)
    {
        // Rows of one group sit together, parameters in numeric order and the baseline first, as in
        // BenchmarkDotNet. The sort is stable, so the same case from several runs keeps the given order.
        var rows = runs.Select(run => ForRun(run.Path, () => Load(run.Path, run.Root)))
            .OrderBy(r => r.Group.Length > 0 ? r.Group : r.Case, Natural.Comparer)
            .ThenBy(r => r.Parameters, Natural.Comparer)
            .ThenBy(r => r.Baseline ? 0 : 1)
            .ThenBy(r => r.Case, Natural.Comparer)
            .ToList();
        var baselines = rows.Where(r => r.Group.Length > 0 && r.Baseline).GroupBy(r => r.Key)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null);
        Row? BaselineOf(Row r) => baselines.GetValueOrDefault(r.Key);
        // A group compares implementations of the same work, so a different final result is suspect.
        rows = rows.Select(r =>
        {
            if (!baselines.TryGetValue(r.Key, out var b)) return r;
            if (b == null) return r with { Flags = (r.Flags + " [multiple matching baselines]").Trim() };
            return r.Result != null && b.Result != null && r.Result != b.Result
                ? r with { Flags = (r.Flags + " [result differs from baseline]").Trim() } : r;
        }).ToList();
        bool ratios = rows.Any(r => BaselineOf(r) != null);
        var environment = rows[0].Environment.Keys;
        var shared = environment.Where(key => rows.Select(r => r.Environment.GetValueOrDefault(key, "")).Distinct().Count() == 1).ToList();
        var varying = environment.Except(shared).ToList();

        var output = new StringBuilder();
        output.AppendLine("```");
        output.AppendLine($"UniBench {Program.Version}");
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
        if (ratios) output.AppendLine("  Ratio    : Median divided by the median of the group's baseline with the same parameters");
        if (allocations)
            output.AppendLine("  Allocated: Managed bytes allocated per unit. CoreCLR counts the measuring thread, median of launches. Mono and\n" +
                "             IL2CPP count every thread in an allocation player (run --allocations). - where neither counted");
        if (trackedMemory)
            output.AppendLine("  Unity tracked memory delta: Median net change in process-wide tracked bytes per measured allocation-player batch");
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
        foreach (var (key, label) in new[] { ("hostOs", "Host OS"), ("hostArchitecture", "Host architecture"), ("cpu", "CPU"), ("headless", "Headless") })
            if (r.Baseline.Conditions.GetValueOrDefault(key) is { Length: > 0 } value)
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
        string[] cells = [r.CaseId ?? r.Metric, Arm(r.Baseline), Arm(r.Candidate), ratio, change, interval, r.Verdict];
        cells = cells.Select(Escape).ToArray();
        int[] widths = headers.Select((h, k) => Math.Max(h.Length, cells[k].Length)).ToArray();
        string Line(string[] values) => "| " + string.Join(" | ", values.Select((v, k) => right[k] ? v.PadLeft(widths[k]) : v.PadRight(widths[k]))) + " |";
        output.AppendLine(Line(headers));
        output.AppendLine("|" + string.Join("|", widths.Select((w, k) => new string('-', w + 1) + (right[k] ? ":" : "-"))) + "|");
        output.AppendLine(Line(cells));
        output.AppendLine();
        output.AppendLine(r.Reason);
        if (r.Interval is { } covered)
            output.AppendLine(FormattableString.Invariant(
                $"Interval coverage {covered.Coverage:P2} (requested {r.Gate.Confidence:P2}, family size {r.Gate.FamilySize})."));
        foreach (var d in r.Differences)
            output.AppendLine($"- {d.Dimension}: {d.Baseline} → {d.Candidate} ({d.Disposition})");
        foreach (var (name, arm) in new[] { ("Baseline", r.Baseline), ("Candidate", r.Candidate) })
        {
            output.AppendLine($"- {name}: {arm.Launches.Failed}/{arm.Launches.Attempted} attempted launches failed ({arm.Launches.Planned} planned)");
            foreach (string warning in arm.Warnings) output.AppendLine($"  - {warning}");
        }
        output.AppendLine();
        output.AppendLine("  Baseline, Candidate : Median of the launch medians");
        output.AppendLine(ComparisonLegend(r.Experiment.HasValue ? r.Gate.Method : null));
        Console.Write(output.ToString());
        return 0;
    }

    private static string ComparisonLegend(string? method) => method switch
    {
        "wilcoxon" => "The ratio is the Hodges–Lehmann estimate on paired log ratios, transformed back to a ratio. " +
            "The Wilcoxon signed-rank interval assumes symmetric paired log ratios.",
        "sign" => "The ratio is the median of the paired log ratios, transformed back to a ratio. " +
            "The sign interval gives distribution-free bounds for the median paired ratio.",
        _ => "The ratio is the candidate median divided by the baseline median."
    };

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
            if (r.Interval == null) Console.WriteLine($"- {item.CaseId}: {r.Reason}");
            foreach (var d in r.Differences)
                Console.WriteLine($"- {item.CaseId}: {d.Dimension} {d.Baseline} → {d.Candidate} ({d.Disposition})");
            foreach (var warning in r.Baseline.Warnings) Console.WriteLine($"- {item.CaseId} baseline: {warning}");
            foreach (var warning in r.Candidate.Warnings) Console.WriteLine($"- {item.CaseId} candidate: {warning}");
        }
        Console.WriteLine(ComparisonLegend(paired ? gate.Method : null));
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

    private static string Escape(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);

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
                "frames" => $"{run.Profile.frames} frames",
                // A First case's median uses only the first, cold operation of each launch.
                "operations" when first.Case.scope == "First" => $"1 of {run.Profile.operations} operations",
                "operations" => $"{run.Profile.operations - 1} of {run.Profile.operations} operations",
                _ => $"{run.Profile.measuredBatches} batches"
            };
            // Each distinct flag once, with how many launches raised it.
            string flags = string.Join(" ", launches
                .SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l.Flags, @"\[[^\]]*\]").Select(m => m.Value).Distinct())
                .GroupBy(f => f).Select(g => g.Count() == launches.Length ? g.Key : $"{g.Key} ×{g.Count()}"));
            string? result = first.Case.kind == "batch" ? run.Trials[^1].Data!.measured[^1].lastResult : null;
            return new(Environment(run.HostOs, run.HostArchitecture, first.Player, run.Headless), run.CaseId, first.Case.parameters,
                first.Case.kind, first.Case.kind == "batch" ? "" : first.Case.scope, "/" + first.Case.unit,
                Steady.Median(medians), medians.Min(), medians.Max(), run.Launches, samples, flags.Trim(),
                first.Case.group ?? "", first.Case.baseline, result, Steady.Allocated(launches), Steady.TrackedMemoryDelta(run));
        }
        var startup = root.Deserialize<Run>(Program.Json) ?? throw new InvalidDataException("Empty run: " + path);
        double[] launchesNs = Program.StartupObservations(startup).Select(ms => ms * 1e6).ToArray();
        return new(Environment(startup.HostOs, startup.HostArchitecture, startup.Trials[0].Player!, startup.Headless), "startup", "",
            "startup", "", "", Steady.Median(launchesNs), launchesNs.Min(), launchesNs.Max(), startup.Launches, "1 launch", "");
    }

    private static Dictionary<string, string> Environment(string os, string arch, PlayerInfo player, bool headless) => new()
    {
        ["Host OS"] = os, ["Host architecture"] = arch, ["CPU"] = player.Cpu, ["Unity"] = player.Unity,
        ["Build GUID"] = player.BuildGuid, ["Backend"] = player.Backend, ["Burst"] = player.Burst, ["Headless"] = headless ? "yes" : "no",
        ["Player"] = player.Development ? "development" : "release", ["Scripts"] = player.Scripts,
        ["IL2CPP compiler"] = player.BuildSettings.Il2cppCompilerConfiguration,
        ["IL2CPP code generation"] = player.BuildSettings.Il2cppCodeGeneration,
        ["Managed stripping"] = player.BuildSettings.ManagedStrippingLevel,
        ["Incremental GC"] = player.BuildSettings.IncrementalGc,
        ["Burst safety checks"] = player.BuildSettings.BurstSafetyChecks
    };
}

// Orders "Cells=64" before "Cells=256" by comparing runs of digits as numbers.
internal sealed class Natural : IComparer<string>
{
    internal static readonly Natural Comparer = new();

    public int Compare(string? x, string? y)
    {
        x ??= "";
        y ??= "";
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                int c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : a.SequenceCompareTo(b);
                if (c != 0) return c;
                continue;
            }
            int d = x[i].CompareTo(y[j]);
            if (d != 0) return d;
            i++;
            j++;
        }
        int rest = (x.Length - i).CompareTo(y.Length - j);
        return rest != 0 ? rest : string.CompareOrdinal(x, y);
    }
}
