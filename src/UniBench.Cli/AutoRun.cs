using System.Diagnostics;

namespace UniBench.Cli;

internal static class AutoRun
{
    private const int PilotLaunches = 3;
    private const int MinimumMainLaunches = 6;
    internal const int MinimumTotalLaunches = PilotLaunches + MinimumMainLaunches;
    private const int MaxLaunches = 200;

    internal static async Task<int> Execute(PlayerTarget player, string id, SteadyProfile initial, int timeout,
        bool headless, string directory, CancellationToken cancel, int cooldown, PlayerTarget? allocation,
        bool trackedMemory, IosDevice? device, MeasurementBudget budget, double precision, HashSet<string> explicitOptions)
    {
        string report = Path.Combine(directory, "auto.json");
        Console.WriteLine(report);
        string pilot = Directory.CreateDirectory(Path.Combine(directory, "preliminary")).FullName;
        var clock = Stopwatch.StartNew();
        int attemptedPilot = 0, mainLaunches = 0;
        int? plannedLaunches = null;
        double? forecast = null, lower = null, upper = null, median = null;
        string? reason = null;
        var profile = initial;
        string unit = "";
        void Save(string verdict)
        {
            var summary = new PrecisionReport(FileFormat.AutoRun,
                FileFormat.Version, id, verdict, reason, attemptedPilot, mainLaunches, plannedLaunches, precision, .95,
                forecast, clock.Elapsed.TotalSeconds, profile, median, lower, upper);
            Program.Save(report, summary);
            if (verdict != "planned") Console.WriteLine(summary.Description(unit));
        }
        int code;
        try
        {
            code = await Steady.Execute("run", player, id, initial, PilotLaunches, timeout, headless, pilot,
                cancel, cooldown, device: device, preliminary: true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            code = ExitCodes.Interrupted;
        }
        if (code != 0)
        {
            attemptedPilot = Attempted(pilot);
            reason = budget.Expired ? "Wall-time budget expired during pilot." : "Pilot collection did not complete.";
            Save("incomplete");
            return code;
        }
        attemptedPilot = PilotLaunches;
        var noise = Read(pilot);
        // Independent pilot, log-normal working model for sizing the median. The final
        // interval uses only fresh launches and does not rely on the working model.
        var logs = noise.Values.Select(v => Math.Log(v)).ToArray();
        double mean = logs.Average();
        double variance = logs.Sum(v => (v - mean) * (v - mean)) / (logs.Length - 1);
        double count = Math.Max(MinimumMainLaunches, Math.Ceiling(Math.PI / 2 * 1.96 * 1.96 * variance / Math.Pow(Math.Log(1 + precision), 2)));
        profile = new SteadyProfile { targetMs = initial.targetMs, warmupMs = initial.warmupMs,
            warmupBatches = initial.warmupBatches, measuredBatches = initial.measuredBatches, frames = initial.frames,
            warmupFrames = initial.warmupFrames, operations = initial.operations };
        double precisionPercent = 100 * precision;
        if (noise.Conditions.GetValueOrDefault("kind") == "batch")
        {
            if (!explicitOptions.Contains("--warmup-ms") && (noise.UnstableWarmup || noise.WithinLaunchHalfChangePercent > precisionPercent))
                profile.warmupMs *= 2;
            if (!explicitOptions.Overlaps(["--target-ms", "--measurement-ms"]) && noise.WithinLaunchMadPercent > precisionPercent)
                profile.targetMs *= 2;
        }
        // Charge observed wall time plus additional nominal timed work per main launch.
        double extra = (profile.warmupMs - initial.warmupMs + (profile.targetMs - initial.targetMs) * profile.measuredBatches) / 1000.0;
        double estimate = count * (clock.Elapsed.TotalSeconds / PilotLaunches + extra);
        if (double.IsFinite(estimate)) forecast = estimate;
        if (double.IsFinite(count)) plannedLaunches = (int)Math.Min(count, int.MaxValue);
        reason = noise.PilotQualityIssue ?? (!double.IsFinite(count) || count > MaxLaunches ? "Pilot cannot size a run within the launch cap."
            : !budget.Fits(estimate) ? "Projected main launches exceed the remaining wall-time budget." : null);
        if (reason == null)
        {
            Save("planned");
            try
            {
                code = await Steady.Execute("run", player, id, profile, (int)count, timeout, headless, directory,
                    cancel, cooldown, allocation, trackedMemory, device, automatic: true);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                code = ExitCodes.Interrupted;
            }
            if (code != 0)
            {
                mainLaunches = Attempted(directory);
                reason = budget.Expired ? "Wall-time budget expired." : "Main collection did not complete.";
                Save("incomplete");
                return code;
            }
            var main = Read(directory);
            mainLaunches = main.Counts.Attempted;
            (median, lower, upper, reason) = Assess(main, precision);
            unit = main.Unit;
        }
        Save(reason == null ? "precise" : "insufficient");
        if (reason == null) return ExitCodes.Success;
        Console.Error.WriteLine(reason);
        return ExitCodes.Undecided;
    }

    internal static (double Median, double Lower, double Upper, string? Reason) Assess(Evidence main, double precision)
    {
        var sorted = main.Values.Order().ToArray();
        // Two-sided 95% sign interval for the median of independent fresh launches.
        int n = sorted.Length, rank = 0;
        double mass = Math.Pow(0.5, n), tail = mass;
        while (tail <= 0.025)
        {
            rank++;
            mass *= (double)(n - rank + 1) / rank;
            tail += mass;
        }
        double median = Steady.Median(sorted);
        double lower = sorted[rank - 1];
        double upper = sorted[n - rank];
        string? reason = null;
        if (main.TimingQualityIssue is string issue) reason = issue;
        else if (main.Conditions.GetValueOrDefault("kind") == "batch" && main.WithinLaunchHalfChangePercent > precision * 100)
            reason = "The first and last halves of the main batches differ by more than the precision target.";
        else if (median <= 0 || lower < median / (1 + precision) || upper > median * (1 + precision))
            reason = "The fixed main sample did not achieve the requested median precision.";
        return (median, lower, upper, reason);
    }

    private static int Attempted(string directory)
    {
        using var partial = RunArchive.Open(Path.Combine(directory, "run.json"));
        return partial.RootElement.GetProperty("trials").GetArrayLength();
    }

    private static Evidence Read(string directory)
    {
        string path = Path.Combine(directory, "run.json");
        using var document = RunArchive.Open(path);
        return Evidence.Read(path, document.RootElement, measureSpread: true);
    }
}
