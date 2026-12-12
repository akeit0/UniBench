using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniBench.Cli;

internal sealed record SteadyRun(int Schema, string Metric, string Executable, string HostOs, string HostArchitecture,
    DateTimeOffset StartedUtc, string CaseId, SteadyProfile Profile, int Launches, int TimeoutSeconds, bool Headless,
    List<SteadyLaunch> Trials, string Tool, int CooldownMs, string Affinity, Pairing? Pairing = null, AllocationLaunch? Allocations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeviceModel = null, CliIdentity? Collector = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditorBuildTarget = null, Guid? ExpectedGuid = null)
{
    public bool Automatic { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Preliminary { get; init; }

    [System.Text.Json.Serialization.JsonPropertyOrder(-1), System.Text.Json.Serialization.JsonRequired]
    public string Type { get; init; } = FileFormat.SteadyRun;
}
internal sealed record SteadyLaunch(int Index, int? ExitCode, string? Error, SteadyResponse? Data, int? Sequence = null);
// A launch of the allocation player built by unibench build --allocations: a development player, for the
// profiler's allocation counter, with release-compiled scripts. It counts allocations for Mono and IL2CPP,
// whose release players cannot. Its timings are not used.
internal sealed record AllocationLaunch(string Executable, SteadyProfile Profile, SteadyLaunch Launch, Guid? ExpectedGuid = null);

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
        "frame" => FrameMetric,
        "operation" => OperationMetric,
        _ => throw new InvalidDataException("Unknown benchmark kind: " + kind)
    };

    internal static async Task<CatalogResponse> Catalog(PlayerTarget player, string directory, int timeout, bool headless, CancellationToken cancel, IosDevice? device = null)
    {
        Directory.CreateDirectory(directory);
        var run = new SteadyRun(FileFormat.Version, PendingMetric, player.Path, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), DateTimeOffset.UtcNow, "", new SteadyProfile(), 1, timeout, headless, [], Program.Version, 0, LaunchAffinity.Observed(), ExpectedGuid: player.BuildGuid);
        var trial = await Launch("list", run, 1, directory, cancel, device);
        cancel.ThrowIfCancellationRequested();
        if (trial.Error != null) throw new IOException($"Catalog probe failed for {player.Path}: {trial.Error}");
        return (CatalogResponse)trial.Data!;
    }

    internal static async Task<int> Execute(string command, PlayerTarget executable, string caseId, SteadyProfile profile,
        int launches, int timeout, bool headless, string directory, CancellationToken cancel, int cooldownMs = 0,
        PlayerTarget? allocationPlayer = null, bool trackedMemory = false, IosDevice? device = null, bool preliminary = false, bool automatic = false)
    {
        bool listing = command == "list";
        var run = new SteadyRun(FileFormat.Version, PendingMetric, executable.Path, device?.Os ?? RuntimeInformation.OSDescription,
            device == null ? RuntimeInformation.ProcessArchitecture.ToString() : "Arm64", DateTimeOffset.UtcNow, caseId, profile,
            listing ? 1 : launches, timeout, headless, [], Program.Version, listing ? 0 : cooldownMs, LaunchAffinity.Observed(), DeviceModel: device?.Model, Collector: Program.Collector, ExpectedGuid: executable.BuildGuid) { Automatic = automatic, Preliminary = preliminary };
        string file = Path.Combine(directory, "run.json");
        if (!listing)
        {
            RunArchive.Header(file, run);
            if (!preliminary && !automatic) Console.WriteLine(file);
        }
        for (int i = 1; i <= run.Launches; i++)
        {
            var trial = await Launch(command, run, i, directory, cancel, device);
            if (!listing) run = RunArchive.Record(file, run, trial);
            if (trial.Error != null)
            {
                Console.Error.WriteLine($"Launch {i}: {trial.Error} (logs in {directory})");
                return cancel.IsCancellationRequested ? ExitCodes.Interrupted : ExitCodes.Failure;
            }
            if (listing)
            {
                foreach (var item in trial.Data!.cases)
                    Console.WriteLine(item.kind switch
                    {
                        "frame" => $"{item.id}\t{item.parameters}\t{item.scope} per frame",
                        "operation" => $"{item.id}\t{item.parameters}\t{item.scope} operation",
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
                Executable = allocationPlayer.Path, ExpectedGuid = allocationPlayer.BuildGuid, Launches = 1, CooldownMs = 0, Trials = [],
                Profile = new SteadyProfile { targetMs = profile.targetMs, warmupBatches = 6, warmupMs = 100,
                    measuredBatches = 5, trackedMemory = trackedMemory }
            };
            var trial = await Launch("run", measure, 0, directory, cancel);
            run = run with { Allocations = new(allocationPlayer.Path, measure.Profile, trial, measure.ExpectedGuid) };
            RunArchive.Header(file, run);
            if (trial.Error == null) File.Delete(Path.Combine(directory, "request-0000.json.result"));
            if (trial.Error != null)
            {
                Console.Error.WriteLine($"Allocation launch: {trial.Error} (logs in {directory})");
                return cancel.IsCancellationRequested ? ExitCodes.Interrupted : ExitCodes.Failure;
            }
        }
        else if (allocationPlayer != null)
            Console.Error.WriteLine($"{caseId}: allocation counts cover batch cases, not {run.Metric}.");
        if (preliminary) return ExitCodes.Success;
        using var saved = RunArchive.Open(file);
        return Summarize(saved.RootElement.Deserialize<SteadyRun>(Program.Json)!);
    }

    internal static async Task<SteadyLaunch> Launch(string command, SteadyRun run, int index, string directory,
        CancellationToken cancel, IosDevice? device = null)
    {
        // An idle pause lets clocks and temperatures settle after the previous process.
        if (run.CooldownMs > 0) await Task.Delay(run.CooldownMs, cancel);
        string path = Path.Combine(directory, $"request-{index:D4}.json");
        var request = new SteadyRequest { protocol = SteadyRequest.Version, token = Guid.NewGuid().ToString("N"), command = command,
            caseId = run.CaseId, profile = run.Profile };
        Program.Save(path, request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(run.TimeoutSeconds));
        var start = device?.Start(run.Executable, request) ?? Program.PlayerStart(run.Executable, directory, index, run.Headless);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        if (device == null) start.Environment["UNIBENCH_STEADY_REQUEST"] = path;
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
            if (device != null)
            {
                if (child.ExitCode != 0)
                {
                    var lines = File.ReadLines(Path.Combine(directory, $"player-{index:D4}.stderr"));
                    string? reason = lines.FirstOrDefault(line => line.Contains("NSLocalizedFailureReason", StringComparison.Ordinal))
                        ?? lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
                    throw new IOException($"iOS launch exited with code {child.ExitCode}. {reason?.Trim()}");
                }
                await device.Fetch(run.Executable, path + ".result", deadline.Token);
            }
            if (!File.Exists(path + ".result"))
                throw new InvalidDataException($"Player exited with code {child.ExitCode} before returning a benchmark result.");
            string result = await File.ReadAllTextAsync(path + ".result", deadline.Token);
            // Read the version first. A player from another protocol has differently shaped fields.
            using var header = JsonDocument.Parse(result);
            int protocol = header.RootElement.TryGetProperty("protocol", out var p) && p.TryGetInt32(out int v) ? v : 0;
            if (protocol != SteadyRequest.Version)
                throw new InvalidDataException($"The player uses UniBench steady-state protocol {protocol}, but this CLI " +
                    $"({Program.Version}) uses {SteadyRequest.Version}. Rebuild the player with the runtime package from this checkout.");
            var received = SteadyResponseConverter.Read(header.RootElement, Program.Json);
            if (received.token != request.token) throw new InvalidDataException("Invalid benchmark response protocol or launch token.");
            response = received;
            if (!string.IsNullOrEmpty(response.error)) throw new InvalidDataException(response.error);
            if (child.ExitCode != 0) throw new IOException($"Player exited with code {child.ExitCode}.");
            VerifyPlayer(response.player, run.ExpectedGuid);
            if (device != null && (response.player.platform != "IPhonePlayer" || response.player.backend != "il2cpp"))
                throw new InvalidDataException("Expected an iOS IL2CPP player.");
            if (command == "run") VerifyMeasurements(run, response);
            else if (response is not CatalogResponse) throw new InvalidDataException("Catalog response contains measurement data.");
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
                if (device != null)
                {
                    // devicectl --console forwards SIGINT to its app. Give it a chance to stop the device
                    // process before falling back to killing the local tool.
                    await ProjectDoctor.Invoke("/bin/kill", ["-INT", child.Id.ToString()], CancellationToken.None);
                    await Task.WhenAny(child.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(3)));
                }
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync();
            }
        }
        return new SteadyLaunch(index, started ? child.ExitCode : null, error, response);
    }

    internal static BuildSettings Settings(PlayerMetadata player)
    {
        var s = player.buildSettings;
        return new(s.il2cppCompilerConfiguration, s.il2cppCodeGeneration, s.managedStrippingLevel, s.incrementalGc, s.burstSafetyChecks, s.managedCodeVariant);
    }

    internal static PlayerInfo VerifyPlayer(PlayerMetadata player, Guid? expectedGuid = null)
    {
        var info = new PlayerInfo(player.backend, player.unity, player.buildGuid, player.platform, player.cpu, player.development,
            player.scripts, player.burst, Settings(player), BuildSource.From(player.provenance));
        info.Validate(expectedGuid);
        return info;
    }

    private static void VerifyMeasurements(SteadyRun run, SteadyResponse data, HashSet<string>? tokens = null)
    {
        var invalid = new InvalidDataException("Incomplete or inconsistent steady-state measurements.");
        if (data.protocol != SteadyRequest.Version)
            throw new InvalidDataException("Unexpected steady-state protocol in the recorded response.");
        Evidence.CheckLaunchToken(data.token, tokens);
        if (!string.IsNullOrEmpty(data.error) || data.cases.Count != 1) throw invalid;
        var item = data.cases[0];
        if (item.id != run.CaseId || item.operationsPerInvocation <= 0 ||
            string.IsNullOrWhiteSpace(item.unit) || data.frequency <= 0 ||
            !ValidNativeCode(item))
            throw invalid;
        string rule = item.validationRule;
        bool validRule = rule == "" ||
            (rule?.StartsWith("rule:", StringComparison.Ordinal) == true && !string.IsNullOrWhiteSpace(rule[5..])) ||
            (item.kind == "batch" && rule?.StartsWith("equals:", StringComparison.Ordinal) == true);
        if (!validRule || (item.inputId != "" && string.IsNullOrWhiteSpace(item.inputId)))
            throw new InvalidDataException("Invalid benchmark input or validation rule identifier.");
        if (data.player.platform == "IPhonePlayer" || data.thermalStateBefore != "" || data.thermalStateAfter != "")
        {
            static bool KnownThermalState(string state) => state is "nominal" or "fair" or "serious" or "critical" or "unknown";
            if (data.player.platform != "IPhonePlayer" || !KnownThermalState(data.thermalStateBefore) || !KnownThermalState(data.thermalStateAfter))
                throw new InvalidDataException("Invalid iOS thermal state observations.");
        }
        if (run.Metric != PendingMetric && MetricFor(item.kind) != run.Metric)
            throw new InvalidDataException("Run metric does not match the measured benchmark kind.");
        if (data.jobWorkers < 0 || item.kind != "batch" && item.operationsPerInvocation != 1) throw invalid;
        if (item.kind == "frame")
        {
            if (data is not FrameResponse frame || run.Profile.trackedMemory) throw invalid;
            VerifyFrames(run.Profile, frame, invalid);
            return;
        }
        if (item.kind == "operation")
        {
            if (data is not OperationResponse operation || run.Profile.trackedMemory) throw invalid;
            var o = operation.operations;
            int n = run.Profile.operations;
            if (item.unit != "operation" ||
                item.fixtureMode != "not-applicable" ||
                o.scope != item.scope || o.scope is not ("First" or "Warm") || (o.scope == "Warm" && n < 2) ||
                o.completion is not ("callback" or "frame") || string.IsNullOrEmpty(o.loadingPriority) || o.setupFrames < 1 ||
                o.ticks.Length != n || o.frames.Length != n || o.gen0Collections.Length != n ||
                o.ticks.Any(t => t < 0) || o.frames.Any(f => f < 0) || o.gen0Collections.Any(c => c < 0))
                throw invalid;
            return;
        }
        if (data is not BatchResponse batch || item.kind != "batch") throw invalid;
        VerifyBatch(run.Profile, batch, invalid);
    }

    private static void VerifyBatch(SteadyProfile profile, BatchResponse data, Exception invalid)
    {
        if (data.trackedMemoryDeltaBytes.Length != (profile.trackedMemory ? profile.measuredBatches : 0) ||
            (profile.trackedMemory && (!data.player.development || data.player.scripts != BuildSettingsMetadata.ExpectedScripts(data.player.buildSettings.managedCodeVariant))))
            throw new InvalidDataException("Inconsistent tracked memory samples for the requested allocation profile.");
        if (data.targetTicks <= 0 ||
            data.cases[0].fixtureMode is not ("none" or "per-batch" or "per-launch" or "per-launch-with-reset") ||
            data.allocationCounter is not ("thread" or "frame" or "unavailable") ||
            data.timerReadTicks.Length != 101 || data.timerReadTicks.Any(t => t < 0) ||
            data.invocations < 1 || data.invocations > SteadyProfile.MaxInvocations ||
            data.harness.Count != 3 || data.warmup.Count < 1 || data.warmup.Count > SteadyProfile.MaxWarmupBatches ||
            data.measured.Count != profile.measuredBatches)
            throw invalid;
        var workload = data.pilot.Concat(data.warmup).Concat(data.confirmation).Concat(data.measured);
        string rule = data.cases[0].validationRule;
        if (rule.StartsWith("equals:", StringComparison.Ordinal) &&
            workload.Any(b => b.resultType.Length == 0 || "equals:" + b.ResultKey != rule))
            throw new InvalidDataException("Recorded batch result does not match the declared equality rule: " + rule);
        if (workload.Concat(data.harness)
            .Any(b => b.gen0Collections < 0 || b.allocatedBytes < -1)) throw invalid;
        void CheckCalibration(List<Batch> attempts, int firstCount)
        {
            if (attempts.Count is < 1 or > SteadyProfile.MaxDoublings + 1) throw invalid;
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
        if (data.targetTicks != Math.Max(100 * timerFloor, (long)Math.Ceiling(profile.targetMs * (double)data.frequency / 1000)))
            throw invalid;
        if (data.warmup.Any(b => b.invocations != data.pilot[^1].invocations || b.ticks < 0) ||
            profile.WarmupUnstable(data.warmup, data.warmup.Sum(b => b.ticks), data.frequency) != data.unstable ||
            data.confirmation[^1].invocations != data.invocations || data.targetReached != (data.confirmation[^1].ticks >= data.targetTicks) ||
            data.measured.Concat(data.harness).Any(b => b.invocations != data.invocations || b.ticks < 0))
            throw invalid;
    }

    internal static bool ValidFramePhases(string[]? phases, string scope) =>
        phases is { Length: > 0 } && phases.All(p => !string.IsNullOrWhiteSpace(p)) &&
        phases.Distinct(StringComparer.Ordinal).Count() == phases.Length && (scope == "Frame" || phases.Contains(scope));

    private static void VerifyFrames(SteadyProfile profile, FrameResponse data, Exception invalid)
    {
        var f = data.frames;
        var item = data.cases[0];
        int n = profile.frames, p = f.phases.Length;
        if (item.unit != "frame" || item.scope != f.scope || !ValidFramePhases(f.phases, f.scope) || !float.IsFinite(f.simulatedDeltaTime) || f.simulatedDeltaTime <= 0 || f.setupFrames < 0 ||
            f.warmupFrames != profile.warmupFrames || f.frameTicks.Length != n || f.frameTicks.Any(t => t < 0) || f.phaseTicks.Length != (long)n * p ||
            f.gen0Collections.Length != n || f.gen0Collections.Any(c => c < 0) ||
            f.fixedSteps.Length != n || f.fixedSteps.Any(c => c < 0) ||
            f.betweenFrameTicks.Length != n || f.betweenFrameTicks.Any(t => t < 0) || item.fixtureMode != "not-applicable")
            throw invalid;
        // Phases run in sequence inside a frame, so their durations cannot exceed the frame's. Each
        // phase run rounds to a tick independently, which allows one tick of excess per run.
        for (int i = 0; i < n; i++)
        {
            decimal limit = (decimal)f.frameTicks[i] + p + Math.Max(0, f.fixedSteps[i] - 1);
            decimal sum = 0;
            for (int j = 0; j < p; j++)
            {
                long ticks = f.phaseTicks[i * p + j];
                if (ticks < 0) throw invalid;
                sum += ticks;
            }
            if (sum > limit) throw invalid;
        }
    }

    // Nanoseconds per measured frame for the gated scope: the whole frame or one phase.
    private static double[] FrameValues(FrameResponse data, int phase = -1)
    {
        var f = data.frames;
        int p = f.phases.Length;
        return Enumerable.Range(0, f.frameTicks.Length)
            .Select(i => (phase < 0 ? f.frameTicks[i] : f.phaseTicks[i * p + phase]) * 1e9 / data.frequency).ToArray();
    }

    internal static double[] MeasuredValues(SteadyResponse data)
    {
        string scope = data.cases.Single().scope;
        if (data is FrameResponse frame)
            return FrameValues(frame, scope == "Frame" ? -1 : Array.IndexOf(frame.frames.phases, scope));
        if (data is OperationResponse operation)
        {
            var ticks = operation.operations.ticks;
            return (scope == "First" ? ticks.Take(1) : ticks.Skip(1)).Select(t => t * 1e9 / data.frequency).ToArray();
        }
        var batch = (BatchResponse)data;
        return batch.measured.Select(batch.NanosecondsPerUnit).ToArray();
    }

    internal static double Quantile(double[] values, double probability) =>
        Statistics.Quantile(values, probability);

    // Allocated is bytes per unit of work, when the player or the run's allocation player could count them.
    internal sealed record Observation(int Index, PlayerInfo Player, CaseInfo Case, double[] Values, double Median, string Flags,
        double? Allocated = null, double? EmptyHarnessShare = null);

    // Batch cases name their native code or say it is unavailable. Frame and operation cases have none.
    private static bool ValidNativeCode(CaseInfo item) => item.kind == "batch"
        ? item.nativeCode == "unavailable" || System.Text.RegularExpressions.Regex.IsMatch(item.nativeCode, @"^il2cpp:[+-][0-9]+$")
        : item.nativeCode == "not-applicable";

    internal static string Bytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        int i = 0;
        while (i < units.Length - 1 && Math.Abs(bytes) >= 1024) { bytes /= 1024; i++; }
        string format = i == 0 && bytes == Math.Round(bytes) ? "0" : "0.##";
        // A per-unit share of a small allocation, such as 32 bytes per call spread over 100,000 elements,
        // would round to "0 B" at two decimals and read as allocation-free. Keep three significant digits.
        if (bytes != 0 && Math.Abs(bytes) < 1)
            format = "0." + new string('#', Math.Max(2, 2 - (int)Math.Floor(Math.Log10(Math.Abs(bytes)))));
        return bytes.ToString(format, System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
    }

    internal static IEnumerable<Observation> Observations(SteadyRun run, HashSet<string>? tokens = null)
    {
        FileFormat.Check(run.Type, run.Schema, FileFormat.SteadyRun, run.CaseId);
        if (!IsMetric(run.Metric) || !run.Profile.IsValid() || run.Profile.trackedMemory || run.Launches < 1 ||
            string.IsNullOrWhiteSpace(run.CaseId))
            throw new InvalidDataException("Unsupported steady-state run: unknown metric or invalid profile.");
        if (run.Trials.FirstOrDefault(t => t.Error != null) is { } failed)
            throw new InvalidDataException($"Incomplete steady-state launch {failed.Index}: {failed.Error}");
        if (run.Trials.Count != run.Launches)
            throw new InvalidDataException($"Incomplete steady-state run: {run.Trials.Count} of {run.Launches} launches recorded.");
        if (run.Metric == PendingMetric) throw new InvalidDataException("Complete run has no measured metric.");
        tokens ??= new(StringComparer.OrdinalIgnoreCase);
        PlayerInfo? player = null;
        CaseInfo? benchmark = null;
        (PlayerInfo Player, CaseInfo Case)? separate = run.Allocations == null ? null : AllocationsOf(run, run.Allocations, tokens);
        int index = 0;
        foreach (var trial in run.Trials)
        {
            var data = trial.Data;
            if (data == null || trial.Index != ++index || trial.Error != null || trial.ExitCode != 0)
                throw new InvalidDataException($"Incomplete steady-state launch {trial.Index}: {trial.Error}");
            VerifyMeasurements(run, data, tokens);
            var info = VerifyPlayer(data.player, run.ExpectedGuid);
            player ??= info;
            var item = data.cases.Single();
            if (run.Allocations?.Launch.Data is { } allocationData && allocationData.jobWorkers != data.jobWorkers)
                throw new InvalidDataException($"Allocation player used {allocationData.jobWorkers} job workers and the timed player used {data.jobWorkers}.");
            if (separate is { } counting && (info.BuildSettings.ManagedCodeVariant == "unrecorded" ||
                counting.Player.BuildSettings.ManagedCodeVariant != info.BuildSettings.ManagedCodeVariant))
                throw new InvalidDataException($"Cannot match allocation player managedCodeVariant ({counting.Player.BuildSettings.ManagedCodeVariant}) to timed player ({info.BuildSettings.ManagedCodeVariant}).");
            if (separate is (var allocationPlayer, var allocationCase) &&
                (allocationPlayer.Backend != info.Backend || allocationPlayer.Unity != info.Unity ||
                 allocationPlayer.Platform != info.Platform || allocationPlayer.Cpu != info.Cpu || allocationPlayer.Burst != info.Burst ||
                 allocationPlayer.Scripts != info.Scripts ||
                 allocationPlayer.BuildSettings != info.BuildSettings || !allocationCase.SameDefinition(item)))
                throw new InvalidDataException("The allocation player differs from the measured player or benchmark. Build both from the same project.");
            if (separate.HasValue && info.Provenance?.SameBenchmark(separate.Value.Player.Provenance) != true)
                throw new InvalidDataException("The allocation player differs in recorded benchmark source provenance. Build both players from the same sources.");
            benchmark ??= item;
            if (player != info || !item.SameDefinition(benchmark) || item.nativeCode != benchmark.nativeCode ||
                (data is FrameResponse frameData &&
                    (frameData.frames.simulatedDeltaTime != ((FrameResponse)run.Trials[0].Data!).frames.simulatedDeltaTime ||
                     !frameData.frames.phases.SequenceEqual(((FrameResponse)run.Trials[0].Data!).frames.phases))))
                throw new InvalidDataException("Player or benchmark definition changed between launches.");
            var firstLaunch = run.Trials[0].Data!;
            if (data.profilerEnabled != firstLaunch.profilerEnabled || data.jobWorkers != firstLaunch.jobWorkers)
                throw new InvalidDataException("Profiler or job worker settings changed between launches.");
            string launchFlags = SettingFlags(info, data.profilerEnabled);
            if (data.thermalStateBefore.Length > 0 && data.thermalStateAfter.Length > 0 &&
                (data.thermalStateBefore != "nominal" || data.thermalStateAfter != "nominal"))
                launchFlags += $" [iOS thermal state: {data.thermalStateBefore} → {data.thermalStateAfter}]";
            if (data is OperationResponse op)
            {
                var o = op.operations;
                var first = ((OperationResponse)run.Trials[0].Data!).operations;
                if (o.completion != first.completion || o.loadingPriority != first.loadingPriority)
                    throw new InvalidDataException("Operation completion or loading priority changed between launches.");
                double[] gated = MeasuredValues(data);
                string operationFlags = launchFlags;
                int gc = o.gen0Collections.Count(c => c > 0);
                if (gc > 0) operationFlags += $" [{o.gen0Collections.Sum(c => (long)c)} gen0 collections in {gc}/{o.ticks.Length} operations]";
                yield return new(trial.Index, info, item, gated, Median(gated), operationFlags);
                continue;
            }
            if (data is FrameResponse frame)
            {
                double[] frames = MeasuredValues(data);
                double typical = Median(frames);
                string frameFlags = launchFlags;
                int gc = frame.frames.gen0Collections.Count(c => c > 0);
                if (gc > 0) frameFlags += $" [{frame.frames.gen0Collections.Sum(c => (long)c)} gen0 collections in {gc}/{frames.Length} frames]";
                int hitches = frames.Count(v => v > 2 * typical);
                if (hitches > 0) frameFlags += $" [{hitches} {(hitches == 1 ? "frame" : "frames")} over twice the median]";
                // The frame metric excludes time between frames. Show when that excluded time is substantial.
                double gap = Median(frame.frames.betweenFrameTicks.Select(t => t * 1e9 / data.frequency).ToArray());
                if (gap > 0.25 * Median(FrameValues(frame)))
                    frameFlags += $" [between-frame time {TimeUnit.Duration(gap)} excluded, median]";
                if (frame.frames.fixedSteps.Distinct().Count() > 1)
                    frameFlags += $" [fixed steps varied: {frame.frames.fixedSteps.Min()}–{frame.frames.fixedSteps.Max()} per frame]";
                yield return new(trial.Index, info, item, frames, typical, frameFlags);
                continue;
            }
            var batch = (BatchResponse)data;
            var values = MeasuredValues(batch);
            double median = Median(values);
            string flags = launchFlags + (batch.targetReached ? "" : " [calibration target missed]") +
                (batch.unstable ? " [warmup unstable]" : "") +
                (values.Any(v => v == 0) ? " [zero-tick batch]" : "");
            // With a fresh fixture per batch, or none, a deterministic workload ends every batch with the same
            // result. A result that changes with the batch means state carries between invocations, so the
            // work per call depends on the calibrated batch size. Per-launch fixtures carry state by design.
            if (item.fixtureMode is not ("per-launch" or "per-launch-with-reset") &&
                batch.pilot.Concat(batch.warmup).Concat(batch.confirmation).Concat(batch.measured)
                    .Select(b => b.ResultKey).Where(k => k.Length > 0).Distinct().Count() > 1)
                flags += " [result varies between batches; state may carry between invocations]";
            // The empty harness is reported, not subtracted. Flag workloads it dominates.
            double harness = Median(batch.harness.Select(batch.NanosecondsPerUnit).ToArray());
            if (median > 0 && harness > 0.2 * median)
                flags += $" [empty harness is {100 * harness / median:F0}% of the measurement]";
            int collected = batch.measured.Count(b => b.gen0Collections > 0);
            if (collected > 0)
                flags += $" [{batch.measured.Sum(b => (long)b.gen0Collections)} gen0 collections in {collected}/{batch.measured.Count} batches]";
            if (values.Length >= 6)
            {
                double first = Median(values[..3]);
                if (Math.Abs(Median(values[^3..]) - first) > 0.10 * first)
                    flags += " [measured batches drifted]";
            }
            yield return new(trial.Index, info, item, values, median, flags, AllocatedPerUnit(batch, item), median > 0 ? harness / median : null);
        }
    }

    // Bytes allocated per unit in the measured batches, or null when the player could not count them.
    private static double? AllocatedPerUnit(BatchResponse data, CaseInfo item)
    {
        if (data.allocationCounter == "unavailable" || data.measured.Any(b => b.allocatedBytes < 0)) return null;
        // The frame counter also sees other threads, which can only add. The smallest batch is the workload's own.
        if (data.allocationCounter == "frame")
            return data.measured.Min(b => b.allocatedBytes / ((double)b.invocations * item.operationsPerInvocation));
        return data.measured.Sum(b => (double)b.allocatedBytes) / data.measured.Sum(b => (double)b.invocations * item.operationsPerInvocation);
    }

    private static (PlayerInfo Player, CaseInfo Case) AllocationsOf(SteadyRun run, AllocationLaunch launch, HashSet<string> tokens)
    {
        var trial = launch.Launch;
        if (trial.Error != null || trial.ExitCode != 0 || trial.Data is not BatchResponse data)
            throw new InvalidDataException($"Incomplete allocation launch: {trial.Error}");
        if (run.Metric != Metric || !launch.Profile.IsValid())
            throw new InvalidDataException("Only batch runs have an allocation launch.");
        VerifyMeasurements(run with { Profile = launch.Profile }, data, tokens);
        var info = VerifyPlayer(data.player, launch.ExpectedGuid);
        if (!info.Development || info.Scripts != BuildSettingsMetadata.ExpectedScripts(info.BuildSettings.ManagedCodeVariant) || data.allocationCounter != "frame")
            throw new InvalidDataException("The allocation launch did not run in an allocation player. Build one with unibench build --allocations.");
        var item = data.cases.Single();
        if (data.measured.Any(b => b.allocatedBytes < 0)) throw new InvalidDataException("The allocation launch counted no allocations.");
        return (info, item);
    }

    internal static double[]? AllocationSamples(SteadyRun run, Observation[] launches)
    {
        if (launches.All(l => l.Allocated.HasValue))
            return launches.Select(l => l.Allocated!.Value).ToArray();
        if (run.Allocations?.Launch.Data is BatchResponse data && AllocatedPerUnit(data, data.cases.Single()) is double value)
            return [value];
        return null;
    }

    internal static string? TrackedMemoryDelta(SteadyRun run)
    {
        if (run.Allocations?.Launch.Data is not BatchResponse { trackedMemoryDeltaBytes: { Length: > 0 } samples }) return null;
        double median = Median(samples.Select(value => (double)value).ToArray());
        return FormattableString.Invariant($"{median:0.#} B/batch");
    }

    internal static int Summarize(SteadyRun run)
    {
        var launches = Observations(run).ToArray();
        if (launches[0].Case.kind == "frame") return SummarizeFrames(run, launches);
        if (launches[0].Case.kind == "operation") return SummarizeOperations(run, launches);
        foreach (var launch in launches)
        {
            var data = (BatchResponse)run.Trials[launch.Index - 1].Data!;
            var harness = Median(data.harness.Select(data.NanosecondsPerUnit).ToArray());
            var unit = TimeUnit.For(launch.Values.Append(launch.Median));
            Console.WriteLine($"  Launch {launch.Index}: {unit.Format(launch.Median)}/{launch.Case.unit}, batches {unit.Value(launch.Values.Min())}–{unit.Value(launch.Values.Max())} {unit.Suffix}, {data.invocations} invocations/batch, empty harness {TimeUnit.Duration(harness)}/{launch.Case.unit}{(launch.Allocated is double a ? $", allocated {Bytes(a)}/{launch.Case.unit}" : "")}{launch.Flags}");
            double TimedMs(List<Batch> batches) => batches.Sum(b => (double)b.ticks) * 1000 / data.frequency;
            string share = launch.Median > 0 ? FormattableString.Invariant($"{100 * harness / launch.Median:F1}%") : "unavailable";
            Console.WriteLine(FormattableString.Invariant($"    Timed work: warmup {data.warmup.Count} batches / {TimedMs(data.warmup):F1} ms ({(data.unstable ? "unstable" : "stable")}), measurement {data.measured.Count} batches / {TimedMs(data.measured):F1} ms"));
            Console.WriteLine($"    Empty harness / measured median {share}, measured minus empty medians {unit.Format(launch.Median - harness)}/{launch.Case.unit} (diagnostic)");
        }
        var medians = launches.Select(o => o.Median).ToArray();
        string allocation = AllocationSamples(run, launches) is { } samples ? $", allocated {Bytes(Median(samples))}/{launches[0].Case.unit}" +
            (launches.Any(l => !l.Allocated.HasValue) ? " (allocation player)" : "") : "";
        Console.WriteLine($"{run.CaseId} ({Describe(launches[0].Player)}), {run.Launches} launches × {run.Profile.measuredBatches} batches: {MedianSummary(medians, launches[0].Case.unit)}{allocation}");
        if (TrackedMemoryDelta(run) is string delta)
            Console.WriteLine($"  Unity tracked memory delta: median {delta} ({((BatchResponse)run.Allocations!.Launch.Data!).invocations} invocations/batch in the allocation player)");
        Console.WriteLine(SettingsLine(launches[0].Player));
        return 0;
    }

    private static int SummarizeOperations(SteadyRun run, Observation[] launches)
    {
        string scope = launches[0].Case.scope;
        foreach (var launch in launches)
        {
            var data = (OperationResponse)run.Trials[launch.Index - 1].Data!;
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
            var data = (FrameResponse)run.Trials[launch.Index - 1].Data!;
            var phases = string.Join(", ", data.frames.phases.Select((phase, index) => $"{phase} {TimeUnit.Duration(Median(FrameValues(data, index)))}"));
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

    internal static string SettingsLine(string backend, bool development, string? scripts, BuildSettings settings, string? burst)
    {
        List<string> parts = [$"{backend} {(development ? "development" : "release")} player"];
        if (scripts != null) parts.Add($"C# optimizations {(scripts == "release" ? "on" : "off")}");
        if (settings.ManagedCodeVariant != "not-applicable") parts.Add($"managed code variant {settings.ManagedCodeVariant}");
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
        (player.IsEditor ? " [Unity Editor]" : player.Development ? " [development player]" : "") +
        (player.Scripts != "release" ? " [scripts compiled without optimizations]" : "") +
        (player.BuildSettings.Il2cppCompilerConfiguration == "Debug" ? " [IL2CPP Debug configuration]" : "") +
        (player.BuildSettings.BurstSafetyChecks == "enabled" ? " [Burst safety checks]" : "") +
        (profiler ? " [profiler recording]" : "");

    internal static string Describe(PlayerInfo player) =>
        player.Burst is "enabled" or "disabled" ? $"{player.Backend}, Burst {player.Burst}" : player.Backend;

    internal static double Median(double[] values) =>
        Statistics.Quantile(values, 0.5);
}
