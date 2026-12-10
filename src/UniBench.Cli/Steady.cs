using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace UniBench.Cli;

internal sealed record SteadyRun(int Schema, string Metric, string Executable, string HostOs, string HostArchitecture,
    DateTimeOffset StartedUtc, string CaseId, SteadyProfile Profile, int Launches, int TimeoutSeconds, bool Headless,
    List<SteadyLaunch> Trials, string Tool, int CooldownMs, Pairing? Pairing = null, AllocationLaunch? Allocations = null)
{
    // Follows the player protocol, whose responses the run embeds.
    internal const int CurrentSchema = SteadyRequest.Version;
}
internal sealed record SteadyLaunch(int Index, int? ExitCode, string? Error, SteadyResponse? Data, int? Sequence = null);
// A launch of the allocation player built by unibench build --allocations: a development player, for the
// profiler's allocation counter, with release-compiled scripts. It counts allocations for Mono and IL2CPP,
// whose release players cannot. Its timings are not used.
internal sealed record AllocationLaunch(string Executable, SteadyProfile Profile, SteadyLaunch Launch);

internal static class Steady
{
    internal const string Metric = "steady-state-batch-ns-per-operation";
    internal const string PendingMetric = "steady-state-pending";
    private const string FrameMetric = "player-loop-ns-per-frame";
    private const string OperationMetric = "async-ns-per-operation";

    internal static bool IsMetric(string value) => value is Metric or FrameMetric or OperationMetric or PendingMetric;

    internal static string MetricFor(string kind) => kind switch
    {
        "batch" => Metric,
        "frames" => FrameMetric,
        "operations" => OperationMetric,
        _ => throw new InvalidDataException("Unknown benchmark kind: " + kind)
    };

    internal static SteadyRun Record(SteadyRun run, SteadyLaunch trial)
    {
        run.Trials.Add(trial);
        if (run.Metric == PendingMetric && trial.Error == null)
            return run with { Metric = MetricFor(trial.Data!.cases.Single().kind) };
        return run;
    }

    internal static async Task<SteadyResponse> Catalog(string player, string directory, int timeout, bool headless, CancellationToken cancel)
    {
        Directory.CreateDirectory(directory);
        var run = new SteadyRun(SteadyRun.CurrentSchema, PendingMetric, player, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), DateTimeOffset.UtcNow, "", new SteadyProfile(), 1, timeout, headless, [], Program.Version, 0);
        var trial = await Launch("list", run, 1, directory, cancel);
        cancel.ThrowIfCancellationRequested();
        if (trial.Error != null) throw new IOException($"Catalog probe failed for {player}: {trial.Error}");
        return trial.Data!;
    }

    internal static async Task<int> Execute(string command, string executable, string caseId, SteadyProfile profile,
        int launches, int timeout, bool headless, string directory, CancellationToken cancel, int cooldownMs = 0,
        string? allocationPlayer = null, bool trackedMemory = false)
    {
        bool listing = command == "list";
        var run = new SteadyRun(SteadyRun.CurrentSchema, PendingMetric, executable, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), DateTimeOffset.UtcNow, caseId, profile,
            listing ? 1 : launches, timeout, headless, [], Program.Version, listing ? 0 : cooldownMs);
        string file = Path.Combine(directory, "run.json");
        if (!listing)
        {
            Program.Save(file, run);
            Console.WriteLine(file);
        }
        for (int i = 1; i <= run.Launches; i++)
        {
            var trial = await Launch(command, run, i, directory, cancel);
            if (!listing)
            {
                run = Record(run, trial);
                Program.Save(file, run);
            }
            if (trial.Error != null)
            {
                Console.Error.WriteLine($"Launch {i}: {trial.Error} (logs in {directory})");
                return cancel.IsCancellationRequested ? 130 : 1;
            }
            if (listing)
            {
                foreach (var item in trial.Data!.cases)
                    Console.WriteLine(item.kind switch
                    {
                        "frames" => $"{item.id}\t{item.parameters}\t{item.scope} per frame",
                        "operations" => $"{item.id}\t{item.parameters}\t{item.scope} operation",
                        _ => $"{item.id}\t{item.parameters}\t{item.operationsPerInvocation} {item.unit}/invocation"
                    });
                if (trial.Data.cases.Count == 0) Console.WriteLine("No benchmark cases registered.");
                return 0;
            }
        }
        if (allocationPlayer != null && run.Metric == Metric)
        {
            // A short run: the allocation counts are exact, and only the measured batches are counted.
            var measure = run with
            {
                Executable = allocationPlayer, Launches = 1, CooldownMs = 0, Trials = [],
                Profile = new SteadyProfile { targetMs = profile.targetMs, warmupBatches = 6, warmupMs = 100,
                    measuredBatches = 5, trackedMemory = trackedMemory }
            };
            var trial = await Launch("run", measure, 0, directory, cancel);
            run = run with { Allocations = new(allocationPlayer, measure.Profile, trial) };
            Program.Save(file, run);
            if (trial.Error != null)
            {
                Console.Error.WriteLine($"Allocation launch: {trial.Error} (logs in {directory})");
                return cancel.IsCancellationRequested ? 130 : 1;
            }
        }
        else if (allocationPlayer != null)
            Console.Error.WriteLine($"{caseId}: allocation counts cover batch cases, not {run.Metric}.");
        return Summarize(run);
    }

    internal static async Task<SteadyLaunch> Launch(string command, SteadyRun run, int index, string directory,
        CancellationToken cancel)
    {
        // An idle pause lets clocks and temperatures settle after the previous process.
        if (run.CooldownMs > 0) await Task.Delay(run.CooldownMs, cancel);
        string path = Path.Combine(directory, $"request-{index:D4}.json");
        var request = new SteadyRequest { protocol = SteadyRequest.Version, token = Guid.NewGuid().ToString("N"), command = command,
            caseId = run.CaseId, profile = run.Profile };
        Program.Save(path, request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(run.TimeoutSeconds));
        var start = Program.PlayerStart(run.Executable, directory, index, run.Headless);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.Environment["UNIBENCH_STEADY_REQUEST"] = path;
        using var child = new Process { StartInfo = start };
        bool started = false;
        SteadyResponse? response = null;
        string? error = null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            started = child.Start();
            if (!started) throw new IOException("Player did not start.");
            async Task Capture(Stream stream, string suffix)
            {
                using var log = File.Create(Path.Combine(directory, $"player-{index:D4}.{suffix}"));
                await stream.CopyToAsync(log, deadline.Token);
            }
            await Task.WhenAll(child.WaitForExitAsync(deadline.Token),
                Capture(child.StandardOutput.BaseStream, "stdout"), Capture(child.StandardError.BaseStream, "stderr"))
                .WaitAsync(deadline.Token);
            if (!File.Exists(path + ".result"))
                throw new InvalidDataException($"Player exited with code {child.ExitCode} before returning a benchmark result.");
            string result = await File.ReadAllTextAsync(path + ".result", deadline.Token);
            // Read the version first. A player from another protocol has differently shaped fields.
            using (var header = JsonDocument.Parse(result))
            {
                int protocol = header.RootElement.TryGetProperty("protocol", out var p) && p.TryGetInt32(out int v) ? v : 0;
                if (protocol != SteadyRequest.Version)
                    throw new InvalidDataException($"The player uses UniBench steady-state protocol {protocol}, but this CLI " +
                        $"({Program.Version}) uses {SteadyRequest.Version}. Rebuild the player with the runtime package from this checkout.");
            }
            response = JsonSerializer.Deserialize<SteadyResponse>(result, Program.Json);
            if (response?.protocol != SteadyRequest.Version || response.token != request.token)
                throw new InvalidDataException("Invalid benchmark response protocol or launch token.");
            if (!string.IsNullOrEmpty(response.error)) throw new InvalidDataException(response.error);
            if (child.ExitCode != 0) throw new IOException($"Player exited with code {child.ExitCode}.");
            VerifyPlayer(response.player);
            if (command == "run") VerifyMeasurements(run, response);
        }
        catch (OperationCanceledException)
        {
            error = cancel.IsCancellationRequested ? "Cancelled." :
                $"Timed out after {run.TimeoutSeconds} seconds. Check that the Player includes UniBench and that the workload finishes within --timeout.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            if (started && !child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync();
            }
        }
        return new SteadyLaunch(index, started ? child.ExitCode : null, error, response);
    }

    internal static BuildSettings Settings(PlayerMetadata player)
    {
        var s = player.buildSettings;
        return new(s.il2cppCompilerConfiguration, s.il2cppCodeGeneration, s.managedStrippingLevel, s.incrementalGc, s.burstSafetyChecks);
    }

    private static PlayerInfo VerifyPlayer(PlayerMetadata player)
    {
        var info = new PlayerInfo(player.backend, player.unity, player.buildGuid, player.platform, player.cpu, player.development,
            player.scripts, player.burst, Settings(player));
        return info.IsValid() ? info : throw new InvalidDataException("Invalid Unity player metadata.");
    }

    private static void VerifyMeasurements(SteadyRun run, SteadyResponse data)
    {
        var invalid = new InvalidDataException("Incomplete or inconsistent steady-state measurements.");
        if (data.protocol != SteadyRequest.Version || !string.IsNullOrEmpty(data.error) || data.cases.Count != 1 ||
            data.cases[0].id != run.CaseId || data.cases[0].operationsPerInvocation <= 0 ||
            string.IsNullOrWhiteSpace(data.cases[0].unit) || data.frequency <= 0)
            throw invalid;
        if (run.Metric != PendingMetric && MetricFor(data.cases[0].kind) != run.Metric)
            throw new InvalidDataException("Run metric does not match the measured benchmark kind.");
        if (data.trackedMemoryDeltaBytes.Length != (run.Profile.trackedMemory ? run.Profile.measuredBatches : 0) ||
            (run.Profile.trackedMemory && (data.cases[0].kind != "batch" || !data.player.development || data.player.scripts != "release")))
            throw new InvalidDataException("Inconsistent tracked memory samples for the requested allocation profile.");
        bool noBatches = data.pilot.Count + data.warmup.Count + data.confirmation.Count + data.harness.Count + data.measured.Count == 0;
        if (data.cases[0].kind == "frames")
        {
            if (data.operations.ticks.Length != 0) throw invalid;
            VerifyFrames(run.Profile, data, invalid);
            return;
        }
        if (data.cases[0].kind == "operations")
        {
            var o = data.operations;
            int n = run.Profile.operations;
            if (!noBatches || data.frames.frameTicks.Length != 0 || data.cases[0].unit != "operation" ||
                data.cases[0].fixtureMode != "not-applicable" ||
                o.scope != data.cases[0].scope || o.scope is not ("First" or "Warm") || (o.scope == "Warm" && n < 2) ||
                o.completion is not ("callback" or "frame") || string.IsNullOrEmpty(o.loadingPriority) || o.setupFrames < 1 ||
                o.ticks.Length != n || o.frames.Length != n || o.gen0Collections.Length != n ||
                o.ticks.Any(t => t < 0) || o.frames.Any(f => f < 0) || o.gen0Collections.Any(c => c < 0))
                throw invalid;
            return;
        }
        if (data.cases[0].kind != "batch" || data.frames.frameTicks.Length != 0 || data.operations.ticks.Length != 0 || data.targetTicks <= 0 ||
            data.cases[0].fixtureMode is not ("none" or "per-batch" or "per-launch" or "per-launch-with-reset") ||
            data.allocationCounter is not ("thread" or "frame" or "unavailable") ||
            data.timerReadTicks.Length != 101 || data.timerReadTicks.Any(t => t < 0) ||
            data.invocations < 1 || data.invocations > SteadyProfile.MaxInvocations || data.pilot.Count is < 1 or > 21 ||
            data.harness.Count != 3 || data.warmup.Count < 1 || data.warmup.Count > SteadyProfile.MaxWarmupBatches ||
            data.measured.Count != run.Profile.measuredBatches)
            throw invalid;
        void CheckCalibration(List<Batch> attempts, int firstCount)
        {
            if (attempts.Count is < 1 or > 21) throw invalid;
            long expected = firstCount;
            foreach (var attempt in attempts)
            {
                if (attempt.invocations != expected || expected > SteadyProfile.MaxInvocations || attempt.ticks < 0 ||
                    (attempt != attempts[^1] && attempt.ticks >= data.targetTicks)) throw invalid;
                expected *= 2;
            }
        }
        CheckCalibration(data.pilot, 1);
        CheckCalibration(data.confirmation, data.pilot[^1].invocations);
        long timerFloor = Math.Max(1, data.timerReadTicks.Order().ElementAt(data.timerReadTicks.Length / 2));
        if (data.targetTicks != Math.Max(100 * timerFloor, (long)Math.Ceiling(run.Profile.targetMs * (double)data.frequency / 1000)))
            throw invalid;
        if (data.warmup.Any(b => b.invocations != data.pilot[^1].invocations || b.ticks < 0) ||
            data.confirmation[^1].invocations != data.invocations || data.targetReached != (data.confirmation[^1].ticks >= data.targetTicks) ||
            data.measured.Concat(data.harness).Any(b => b.invocations != data.invocations || b.ticks < 0))
            throw invalid;
    }

    private static void VerifyFrames(SteadyProfile profile, SteadyResponse data, Exception invalid)
    {
        var f = data.frames;
        var item = data.cases[0];
        int n = profile.frames, p = f.phases.Length;
        if (item.unit != "frame" || item.scope != f.scope || p < 1 || f.phases.Distinct().Count() != p ||
            (f.scope != "Frame" && !f.phases.Contains(f.scope)) || !(f.simulatedDeltaTime > 0) || f.setupFrames < 0 ||
            f.warmupFrames != profile.warmupFrames || f.frameTicks.Length != n || f.phaseTicks.Length != (long)n * p ||
            f.gen0Collections.Length != n || f.gen0Collections.Any(c => c < 0) ||
            f.fixedSteps.Length != n || f.fixedSteps.Any(c => c < 0) ||
            f.betweenFrameTicks.Length != n || f.betweenFrameTicks.Any(t => t < 0) || item.fixtureMode != "not-applicable" ||
            data.pilot.Count + data.warmup.Count + data.confirmation.Count + data.harness.Count + data.measured.Count != 0)
            throw invalid;
        // Phases run in sequence inside a frame, so their durations cannot exceed the frame's. Each
        // phase run rounds to a tick independently, which allows one tick of excess per run.
        for (int i = 0; i < n; i++)
        {
            long tolerance = p + Math.Max(0, f.fixedSteps[i] - 1);
            long sum = 0;
            for (int j = 0; j < p; j++)
            {
                long ticks = f.phaseTicks[i * p + j];
                if (ticks < 0) throw invalid;
                sum += ticks;
            }
            if (sum > f.frameTicks[i] + tolerance) throw invalid;
        }
    }

    // Nanoseconds per measured frame for the gated scope: the whole frame or one phase.
    internal static double[] FrameValues(SteadyResponse data, string? scope = null)
    {
        var f = data.frames;
        int p = f.phases.Length, phase = Array.IndexOf(f.phases, scope ?? f.scope);
        return Enumerable.Range(0, f.frameTicks.Length)
            .Select(i => (phase < 0 ? f.frameTicks[i] : f.phaseTicks[i * p + phase]) * 1e9 / data.frequency).ToArray();
    }

    internal static double Quantile(double[] values, double probability) =>
        Statistics.Quantile(values, probability);

    // Allocated is bytes per unit of work, when the player or the run's allocation player could count them.
    internal sealed record Observation(int Index, PlayerInfo Player, CaseInfo Case, double[] Values, double Median, string Flags,
        double? Allocated = null);

    internal static string Bytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        int i = 0;
        while (i < units.Length - 1 && Math.Abs(bytes) >= 1024) { bytes /= 1024; i++; }
        return bytes.ToString(i == 0 && bytes == Math.Round(bytes) ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
    }

    internal static IEnumerable<Observation> Observations(SteadyRun run)
    {
        if (run.Schema != SteadyRun.CurrentSchema || !IsMetric(run.Metric) ||
            !run.Profile.IsValid() || run.Profile.trackedMemory || run.Launches < 1 ||
            string.IsNullOrWhiteSpace(run.CaseId))
            throw new InvalidDataException($"Unsupported steady-state run: this CLI reads schema {SteadyRun.CurrentSchema} with a valid profile.");
        if (run.Trials.FirstOrDefault(t => t.Error != null) is { } failed)
            throw new InvalidDataException($"Incomplete steady-state launch {failed.Index}: {failed.Error}");
        if (run.Trials.Count != run.Launches)
            throw new InvalidDataException($"Incomplete steady-state run: {run.Trials.Count} of {run.Launches} launches recorded.");
        if (run.Metric == PendingMetric) throw new InvalidDataException("Complete run has no measured metric.");
        PlayerInfo? player = null;
        CaseInfo? benchmark = null;
        (PlayerInfo Player, CaseInfo Case, double Allocated)? separate = run.Allocations == null ? null : AllocationsOf(run, run.Allocations);
        int index = 0;
        foreach (var trial in run.Trials)
        {
            var data = trial.Data;
            if (data == null || trial.Index != ++index || trial.Error != null || trial.ExitCode != 0)
                throw new InvalidDataException($"Incomplete steady-state launch {trial.Index}: {trial.Error}");
            VerifyMeasurements(run, data);
            var info = VerifyPlayer(data.player);
            player ??= info;
            var item = data.cases.Single();
            if (separate is (var allocationPlayer, var allocationCase, _) &&
                (allocationPlayer.Backend != info.Backend || allocationPlayer.Unity != info.Unity ||
                 allocationPlayer.Platform != info.Platform || allocationPlayer.Cpu != info.Cpu || allocationPlayer.Burst != info.Burst ||
                 allocationPlayer.BuildSettings != info.BuildSettings || JsonSerializer.Serialize(allocationCase, Program.Json) != JsonSerializer.Serialize(item, Program.Json)))
                throw new InvalidDataException("The allocation player differs from the measured player or benchmark. Build both from the same project.");
            benchmark ??= item;
            if (player != info || item.unit != benchmark.unit || item.parameters != benchmark.parameters ||
                item.fixtureMode != benchmark.fixtureMode ||
                item.operationsPerInvocation != benchmark.operationsPerInvocation || item.kind != benchmark.kind ||
                item.group != benchmark.group || item.baseline != benchmark.baseline ||
                item.scope != benchmark.scope || (item.kind == "frames" &&
                    (data.frames.simulatedDeltaTime != run.Trials[0].Data!.frames.simulatedDeltaTime ||
                     !data.frames.phases.SequenceEqual(run.Trials[0].Data!.frames.phases))))
                throw new InvalidDataException("Player or benchmark definition changed between launches.");
            if (item.kind == "operations")
            {
                var o = data.operations;
                var first = run.Trials[0].Data!.operations;
                if (o.completion != first.completion || o.loadingPriority != first.loadingPriority)
                    throw new InvalidDataException("Operation completion or loading priority changed between launches.");
                double[] all = o.ticks.Select(t => t * 1e9 / data.frequency).ToArray();
                double[] gated = item.scope == "First" ? all[..1] : all[1..];
                string operationFlags = SettingFlags(info, data.profilerEnabled);
                int gc = o.gen0Collections.Count(c => c > 0);
                if (gc > 0) operationFlags += $" [{o.gen0Collections.Sum(c => (long)c)} gen0 collections in {gc}/{all.Length} operations]";
                yield return new(trial.Index, info, item, gated, Median(gated), operationFlags);
                continue;
            }
            if (item.kind == "frames")
            {
                double[] frames = FrameValues(data);
                double typical = Median(frames);
                string frameFlags = SettingFlags(info, data.profilerEnabled);
                int gc = data.frames.gen0Collections.Count(c => c > 0);
                if (gc > 0) frameFlags += $" [{data.frames.gen0Collections.Sum(c => (long)c)} gen0 collections in {gc}/{frames.Length} frames]";
                int hitches = frames.Count(v => v > 2 * typical);
                if (hitches > 0) frameFlags += $" [{hitches} {(hitches == 1 ? "frame" : "frames")} over twice the median]";
                // The frame metric excludes time between frames. Show when that excluded time is substantial.
                double gap = Median(data.frames.betweenFrameTicks.Select(t => t * 1e9 / data.frequency).ToArray());
                if (gap > 0.25 * Median(FrameValues(data, "Frame")))
                    frameFlags += $" [between-frame time {TimeUnit.Duration(gap)} excluded, median]";
                if (data.frames.fixedSteps.Distinct().Count() > 1)
                    frameFlags += $" [fixed steps varied: {data.frames.fixedSteps.Min()}–{data.frames.fixedSteps.Max()} per frame]";
                yield return new(trial.Index, info, item, frames, typical, frameFlags);
                continue;
            }
            double NsPerOp(Batch b) => b.ticks * 1e9 / data.frequency / b.invocations / item.operationsPerInvocation;
            double[] values = data.measured.Select(NsPerOp).ToArray();
            double median = Median(values);
            string flags = SettingFlags(info, data.profilerEnabled) + (data.targetReached ? "" : " [calibration target missed]") +
                (data.unstable ? " [warmup unstable]" : "") +
                (values.Any(v => v == 0) ? " [zero-tick batch]" : "");
            // With a fresh fixture per batch, or none, a deterministic workload ends every batch with the same
            // result. A result that changes with the batch means state carries between invocations, so the
            // work per call depends on the calibrated batch size. Per-launch fixtures carry state by design.
            if (item.fixtureMode is not ("per-launch" or "per-launch-with-reset") &&
                data.pilot.Concat(data.warmup).Concat(data.confirmation).Concat(data.measured)
                    .Select(b => b.lastResult).Distinct().Count() > 1)
                flags += " [result varies between batches; state may carry between invocations]";
            // The empty harness is reported, not subtracted. Flag workloads it dominates.
            double harness = Median(data.harness.Select(NsPerOp).ToArray());
            if (median > 0 && harness > 0.2 * median)
                flags += $" [empty harness is {100 * harness / median:F0}% of the measurement]";
            int collected = data.measured.Count(b => b.gen0Collections > 0);
            if (collected > 0)
                flags += $" [{data.measured.Sum(b => (long)b.gen0Collections)} gen0 collections in {collected}/{data.measured.Count} batches]";
            if (values.Length >= 6)
            {
                double first = Median(values[..3]);
                if (Math.Abs(Median(values[^3..]) - first) > 0.10 * first)
                    flags += " [measured batches drifted]";
            }
            yield return new(trial.Index, info, item, values, median, flags, AllocatedPerUnit(data, item) ?? separate?.Allocated);
        }
    }

    // Bytes allocated per unit in the measured batches, or null when the player could not count them.
    private static double? AllocatedPerUnit(SteadyResponse data, CaseInfo item)
    {
        if (data.allocationCounter == "unavailable" || data.measured.Any(b => b.allocatedBytes < 0)) return null;
        // The frame counter also sees other threads, which can only add. The smallest batch is the workload's own.
        if (data.allocationCounter == "frame")
            return data.measured.Min(b => b.allocatedBytes / ((double)b.invocations * item.operationsPerInvocation));
        return data.measured.Sum(b => (double)b.allocatedBytes) / data.measured.Sum(b => (double)b.invocations * item.operationsPerInvocation);
    }

    private static (PlayerInfo Player, CaseInfo Case, double Allocated) AllocationsOf(SteadyRun run, AllocationLaunch launch)
    {
        var trial = launch.Launch;
        if (trial.Error != null || trial.ExitCode != 0 || trial.Data is not { } data)
            throw new InvalidDataException($"Incomplete allocation launch: {trial.Error}");
        if (run.Metric != Metric || !launch.Profile.IsValid())
            throw new InvalidDataException("Only batch runs have an allocation launch.");
        VerifyMeasurements(run with { Profile = launch.Profile }, data);
        var info = VerifyPlayer(data.player);
        if (!info.Development || info.Scripts != "release" || data.allocationCounter != "frame")
            throw new InvalidDataException("The allocation launch did not run in an allocation player. Build one with unibench build --allocations.");
        var item = data.cases.Single();
        return (info, item, AllocatedPerUnit(data, item) ?? throw new InvalidDataException("The allocation launch counted no allocations."));
    }

    // The median over launches of the bytes allocated per unit, or null unless every launch counted them.
    internal static double? Allocated(IReadOnlyList<Observation> launches) =>
        launches.All(l => l.Allocated != null) ? Median(launches.Select(l => l.Allocated!.Value).ToArray()) : null;

    internal static string? TrackedMemoryDelta(SteadyRun run)
    {
        if (run.Allocations?.Launch.Data?.trackedMemoryDeltaBytes is not { Length: > 0 } samples) return null;
        double median = Median(samples.Select(value => (double)value).ToArray());
        return FormattableString.Invariant($"{median:0.#} B/batch");
    }

    internal static int Summarize(SteadyRun run)
    {
        var launches = Observations(run).ToArray();
        if (launches[0].Case.kind == "frames") return SummarizeFrames(run, launches);
        if (launches[0].Case.kind == "operations") return SummarizeOperations(run, launches);
        foreach (var launch in launches)
        {
            var data = run.Trials[launch.Index - 1].Data!;
            var harness = Median(data.harness.Select(b => b.ticks * 1e9 / data.frequency / b.invocations / launch.Case.operationsPerInvocation).ToArray());
            var unit = TimeUnit.For(launch.Values.Append(launch.Median));
            Console.WriteLine($"  Launch {launch.Index}: {unit.Format(launch.Median)}/{launch.Case.unit}, batches {unit.Value(launch.Values.Min())}–{unit.Value(launch.Values.Max())} {unit.Suffix}, {data.invocations} invocations/batch, empty harness {TimeUnit.Duration(harness)}/{launch.Case.unit}{(launch.Allocated is double a ? $", allocated {Bytes(a)}/{launch.Case.unit}" : "")}{launch.Flags}");
        }
        var medians = launches.Select(o => o.Median).ToArray();
        string allocation = Allocated(launches) is double bytes ? $", allocated {Bytes(bytes)}/{launches[0].Case.unit}" +
            (run.Allocations != null ? " (allocation player)" : "") : "";
        Console.WriteLine($"{run.CaseId} ({Describe(launches[0].Player)}), {run.Launches} launches × {run.Profile.measuredBatches} batches: {MedianSummary(medians, launches[0].Case.unit)}{allocation}");
        if (TrackedMemoryDelta(run) is string delta)
            Console.WriteLine($"  Unity tracked memory delta: median {delta} ({run.Allocations!.Launch.Data!.invocations} invocations/batch in the allocation player)");
        Console.WriteLine(SettingsLine(launches[0].Player));
        return 0;
    }

    private static int SummarizeOperations(SteadyRun run, Observation[] launches)
    {
        string scope = launches[0].Case.scope;
        foreach (var launch in launches)
        {
            var data = run.Trials[launch.Index - 1].Data!;
            var o = data.operations;
            double[] all = o.ticks.Select(t => t * 1e9 / data.frequency).ToArray();
            var unit = TimeUnit.For(all);
            string warm = all.Length > 1 ? $", warm median {unit.Format(Median(all[1..]))} (range {unit.Value(all[1..].Min())}–{unit.Value(all[1..].Max())} {unit.Suffix})" : "";
            string spanned = o.frames.Min() == o.frames.Max() ? $"{o.frames.Min()}" : $"{o.frames.Min()}–{o.frames.Max()}";
            Console.WriteLine(FormattableString.Invariant($"  Launch {launch.Index}: first {unit.Format(all[0])}{warm}, frames spanned {spanned}, completion by {o.completion}, loading priority {o.loadingPriority}{launch.Flags}"));
        }
        var medians = launches.Select(o => o.Median).ToArray();
        Console.WriteLine($"{run.CaseId} ({Describe(launches[0].Player)}), {run.Launches} launches × {run.Profile.operations} operations: {MedianSummary(medians, "operation", scope)}");
        Console.WriteLine(SettingsLine(launches[0].Player));
        return 0;
    }

    private static int SummarizeFrames(SteadyRun run, Observation[] launches)
    {
        string scope = launches[0].Case.scope;
        foreach (var launch in launches)
        {
            var data = run.Trials[launch.Index - 1].Data!;
            var phases = string.Join(", ", data.frames.phases.Select(phase => $"{phase} {TimeUnit.Duration(Median(FrameValues(data, phase)))}"));
            double p95 = Quantile(launch.Values, 0.95), max = launch.Values.Max();
            var unit = TimeUnit.For(launch.Median, p95, max);
            Console.WriteLine(FormattableString.Invariant($"  Launch {launch.Index}: {unit.Format(launch.Median)}/frame ({scope}), p95 {unit.Format(p95)}, max {unit.Format(max)}, {data.frames.setupFrames} setup frames, {data.frames.simulatedDeltaTime * 1000:F3} ms simulated/frame, {data.frames.fixedSteps.Sum()} fixed steps{launch.Flags}"));
            Console.WriteLine($"    phase medians: {phases}");
            Console.WriteLine($"    between frames (excluded): median {TimeUnit.Duration(Median(data.frames.betweenFrameTicks.Select(t => t * 1e9 / data.frequency).ToArray()))}");
        }
        var medians = launches.Select(o => o.Median).ToArray();
        Console.WriteLine($"{run.CaseId} ({Describe(launches[0].Player)}), {run.Launches} launches × {run.Profile.frames} frames: {MedianSummary(medians, "frame", scope)}");
        Console.WriteLine(SettingsLine(launches[0].Player));
        return 0;
    }

    // "median 1.127 ms/frame (Update) (launch medians 1.127–1.128 ms)", one unit for the whole group.
    private static string MedianSummary(double[] medians, string per, string? scope = null)
    {
        double median = Median(medians);
        var unit = TimeUnit.For(medians.Append(median));
        return $"median {unit.Format(median)}/{per}{(scope == null ? "" : $" ({scope})")} " +
            $"(launch medians {unit.Value(medians.Min())}–{unit.Value(medians.Max())} {unit.Suffix})";
    }

    // The settings that change generated code, the collector or engine overhead, in one line.
    internal static string SettingsLine(PlayerInfo player) =>
        SettingsLine(player.Backend, player.Development, player.Scripts, player.BuildSettings, player.Burst);

    internal static string SettingsLine(string backend, bool development, string scripts, BuildSettings settings, string? burst)
    {
        List<string> parts = [$"{backend} {(development ? "development" : "release")} player", $"{scripts} scripts"];
        if (settings.Il2cppCompilerConfiguration != "not-applicable")
            parts.Add($"IL2CPP {settings.Il2cppCompilerConfiguration} {settings.Il2cppCodeGeneration}");
        parts.Add($"stripping {settings.ManagedStrippingLevel}");
        if (settings.IncrementalGc != "not-applicable") parts.Add($"incremental GC {settings.IncrementalGc}");
        if (burst is "enabled" or "disabled")
            parts.Add($"Burst {burst}" + (settings.BurstSafetyChecks is "enabled" ? " with safety checks" : ""));
        return "Settings: " + string.Join(", ", parts);
    }

    // Settings that make timings unrepresentative of a shipped release player.
    internal static string SettingFlags(PlayerInfo player, bool profiler) =>
        (player.Development ? " [development player]" : "") +
        (player.Scripts != "release" ? " [scripts compiled without optimizations]" : "") +
        (player.BuildSettings.Il2cppCompilerConfiguration == "Debug" ? " [IL2CPP Debug configuration]" : "") +
        (player.BuildSettings.BurstSafetyChecks == "enabled" ? " [Burst safety checks]" : "") +
        (profiler ? " [profiler recording]" : "");

    internal static string Describe(PlayerInfo player) =>
        player.Burst is "enabled" or "disabled" ? $"{player.Backend}, Burst {player.Burst}" : player.Backend;

    internal static double Median(double[] values) =>
        Statistics.Quantile(values, 0.5);
}
