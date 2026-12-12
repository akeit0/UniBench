using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// A standalone peer for testing the startup and steady-state collectors without a Unity player.
// UNIBENCH_FIXTURE_SCENARIO selects a failure. A cost.txt beside the executable sets the
// synthetic steady-state cost in nanoseconds per invocation (default 1000). An allocation-player file
// beside it makes the fixture an allocation player: a development build with release scripts whose
// frame counter sees 32 bytes per invocation, plus 1000 bytes from another thread in every batch but one.
if (args is ["--block-order", var blocks, var seed])
{
    Console.WriteLine(UniBench.Cli.BlockSchedule.Create(int.Parse(blocks), int.Parse(seed)));
    return 0;
}
string log = args[Array.IndexOf(args, "-logFile") + 1];
string? scenario = Environment.GetEnvironmentVariable("UNIBENCH_FIXTURE_SCENARIO");
bool allocationPlayer = File.Exists(Path.Combine(AppContext.BaseDirectory, "allocation-player"));
File.WriteAllText(log, scenario);
if (scenario == "early-exit" && Path.GetFileName(log) == "player-0002.log")
    return 17;
if (scenario == "timeout")
    await Task.Delay(Timeout.Infinite);

var player = new
{
    backend = "mono", unity = "6000.6.11f1", buildGuid = "11111111111111111111111111111111",
    platform = OperatingSystem.IsWindows() ? "WindowsPlayer" : "OSXPlayer",
    provenance = new { benchmarkCommit = "fixture", benchmarkWorktree = "clean", builderVersion = "", builderCommit = "", builderWorktree = "", builderModuleId = "", benchmarkChanges = "", stagedInputs = "sha256:" + new string('f', 64), packageSources = "" },
    cpu = "fixture", development = allocationPlayer, scripts = "release", burst = "absent",
    buildSettings = new
    {
        il2cppCompilerConfiguration = "not-applicable", il2cppCodeGeneration = "not-applicable",
        managedStrippingLevel = "Disabled", incrementalGc = "enabled", managedCodeVariant = "Release", burstSafetyChecks = "not-applicable"
    }
};

if (Environment.GetEnvironmentVariable("UNIBENCH_STEADY_REQUEST") is { Length: > 0 } requestPath)
    return Steady(requestPath);

string token = Environment.GetEnvironmentVariable("UNIBENCH_STARTUP_TOKEN")!;
int port = int.Parse(Environment.GetEnvironmentVariable("UNIBENCH_STARTUP_PORT")!);
using var socket = new UdpClient(AddressFamily.InterNetwork);
socket.Connect(IPAddress.Loopback, port);
await socket.SendAsync(Encoding.UTF8.GetBytes(token));
await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
{
    protocol = 2, token = scenario == "bad-token" ? "wrong" : token,
    player.backend, player.unity, player.buildGuid, player.platform, player.cpu, player.development, player.scripts, player.burst, player.buildSettings, player.provenance
}));
var acknowledgement = await socket.ReceiveAsync();
if (Encoding.UTF8.GetString(acknowledgement.Buffer) != token)
    return 19;
return scenario == "failed-shutdown" ? 18 : 0;

// Mirrors the player's calibration sequence with a deterministic cost so the host's checks and
// summaries have exact expected values. fixture/frames reports player-loop frames whose Update phase
// costs the same amount.
int Steady(string path)
{
    using var request = JsonDocument.Parse(File.ReadAllText(path));
    var root = request.RootElement;
    var profile = root.GetProperty("profile");
    string costFile = Path.Combine(AppContext.BaseDirectory, "cost.txt");
    long cost = File.Exists(costFile) ? long.Parse(File.ReadAllText(costFile).Trim()) : 1000;
    if (scenario == "steady-split-pairs" && new FileInfo(path).Directory?.Name == "candidate" &&
        Path.GetFileName(path) is "request-0001.json" or "request-0002.json") cost *= 2;
    const long frequency = 1_000_000_000;
    string command = root.GetProperty("command").GetString()!;
    string caseId = root.GetProperty("caseId").GetString()!;
    var work = new { id = "fixture/work", parameters = "fixture", unit = "operation", operationsPerInvocation = 1, kind = "batch",
        fixtureMode = "none", group = "", baseline = false, scope = "", nativeCode = "unavailable" };
    var frameCase = new { id = "fixture/frames", parameters = "fixture", unit = "frame", operationsPerInvocation = 1, kind = "frame",
        fixtureMode = "not-applicable", group = "", baseline = false, scope = "Update", nativeCode = "not-applicable" };
    var loadCase = new { id = "fixture/load", parameters = "fixture", unit = "operation", operationsPerInvocation = 1, kind = "operation",
        fixtureMode = "not-applicable", group = "", baseline = false, scope = "Warm", nativeCode = "not-applicable" };
    var pairedWork = new { work.id, work.parameters, work.unit, work.operationsPerInvocation, work.kind,
        work.fixtureMode, work.group, work.baseline, work.scope, work.nativeCode,
        inputId = "fixture/v1", validationRule = "equals:System.String:ok" };
    var alternative = pairedWork with { id = "fixture/alternative" };
    bool paired = scenario == "case-pair";
    bool alternate = paired && caseId == alternative.id;
    if (alternate) cost *= 2;
    bool frames = command == "run" && caseId == frameCase.id;
    bool loads = command == "run" && caseId == loadCase.id;
    // The steady-stateful scenario returns a running count, as a workload that mutates its fixture would.
    string Result(int invocations) => scenario == "steady-stateful" ? invocations.ToString() : "ok";
    object Batch(int invocations, long ticks) => new { invocations, ticks, gen0Collections = 0, lastResult = Result(invocations), resultType = "System.String", allocatedBytes = 0L };
    int collectedBatches = 0;
    object Collected(int invocations, long ticks) =>
        new { invocations, ticks, gen0Collections = scenario == "steady-gc" ? 2 : 0, lastResult = Result(invocations), resultType = "System.String",
            allocatedBytes = allocationPlayer ? invocations * 32L + (collectedBatches++ == 1 ? 0 : 1000) : invocations * 24L };
    var pilot = new List<object>();
    long target = Math.Max(1000, (long)Math.Ceiling(profile.GetProperty("targetMs").GetInt32() * (double)frequency / 1000));
    int count = 1;
    for (; !frames && !loads; count *= 2)
    {
        pilot.Add(Batch(count, count * cost));
        if (count * cost >= target) break;
    }
    int extra = scenario == "steady-inconsistent" ? 1 : 0;
    bool batches = !frames && !loads;
    int measured = batches ? profile.GetProperty("measuredBatches").GetInt32() + extra : 0;
    int warmup = batches ? profile.GetProperty("warmupBatches").GetInt32() : 0;
    long minimumWarmupTicks = profile.GetProperty("warmupMs").GetInt32() * (frequency / 1000);
    if (batches)
        warmup = Math.Min(1000, Math.Max(warmup, (int)Math.Ceiling((double)minimumWarmupTicks / (count * cost))));
    // The first operation is cold: five times the warm cost, spanning three frames instead of one.
    int operationCount = loads ? profile.GetProperty("operations").GetInt32() + extra : 0;
    var operationData = new
    {
        scope = loads ? loadCase.scope : "",
        completion = loads ? "callback" : "",
        loadingPriority = loads ? "BelowNormal" : "",
        setupFrames = loads ? 1 : 0,
        ticks = Enumerable.Range(0, operationCount).Select(i => i == 0 ? 5 * cost : cost).ToArray(),
        frames = Enumerable.Range(0, operationCount).Select(i => i == 0 ? 3 : 1).ToArray(),
        gen0Collections = Enumerable.Range(0, operationCount).Select(i => scenario == "steady-gc" ? 1 : 0).ToArray()
    };

    string[] phases = ["TimeUpdate", "Initialization", "EarlyUpdate", "FixedUpdate", "PreUpdate", "Update", "PreLateUpdate", "PostLateUpdate"];
    int frameCount = frames ? profile.GetProperty("frames").GetInt32() + extra : 0;
    // Every tenth frame is a hitch in the frames-hitch scenario. Other phases cost 100 ticks each.
    long Update(int frame) => scenario == "frames-hitch" && frame % 10 == 9 ? 10 * cost : cost;
    var frameData = new
    {
        scope = frames ? frameCase.scope : "",
        simulatedDeltaTime = frames ? 0.02f : 0f,
        setupFrames = frames ? 2 : 0,
        warmupFrames = frames ? profile.GetProperty("warmupFrames").GetInt32() : 0,
        phases = frames ? phases : [],
        frameTicks = Enumerable.Range(0, frameCount).Select(i => 7 * 100 + Update(i) + 50).ToArray(),
        phaseTicks = Enumerable.Range(0, frameCount).SelectMany(i => phases.Select(p => p == "Update" ? Update(i) : 100L)).ToArray(),
        gen0Collections = Enumerable.Range(0, frameCount).Select(i => scenario == "steady-gc" && i % 2 == 0 ? 1 : 0).ToArray(),
        fixedSteps = Enumerable.Range(0, frameCount).Select(i => scenario == "frames-hitch" && i % 10 == 9 ? 2 : 1).ToArray(),
        // Time outside the phases. The frames-gap scenario spends twice the frame there.
        betweenFrameTicks = Enumerable.Range(0, frameCount).Select(i => scenario == "frames-gap" ? 2 * (7 * 100 + Update(i) + 50) : 20L).ToArray()
    };
    string error = scenario == "steady-error" || scenario == "suite-frame-error" && frames ? "Fixture workload failed." :
        command == "run" && caseId != work.id && caseId != frameCase.id && caseId != loadCase.id && !alternate ? "Unknown benchmark case: " + caseId : "";
    object[] cases = command == "list"
        ? (File.Exists(Path.Combine(AppContext.BaseDirectory, "omit-frames")) ? [work, loadCase] : [work, frameCase, loadCase])
        : [frames ? frameCase : loads ? loadCase : work];
    if (paired)
        cases = command == "list"
            ? [pairedWork, alternative, alternative with { id = "fixture/other-input", inputId = "fixture/v2" }]
            : [alternate ? alternative : pairedWork];
    var response = new
    {
        protocol = scenario == "steady-old-protocol" ? 11 : 12,
        token = scenario == "steady-bad-token" ? "wrong" : root.GetProperty("token").GetString(),
        error,
        player,
        cases,
        frequency,
        profilerEnabled = false,
        jobWorkers = 0
    };
    var payload = JsonSerializer.SerializeToNode(response)!.AsObject();
    if (command == "run" && frames) payload["frames"] = JsonSerializer.SerializeToNode(frameData);
    else if (command == "run" && loads) payload["operations"] = JsonSerializer.SerializeToNode(operationData);
    else if (command == "run")
    {
        var batch = JsonSerializer.SerializeToElement(new
        {
            timerReadTicks = batches ? Enumerable.Repeat(10L, 101).ToArray() : [],
            targetTicks = batches ? target : 0,
            invocations = batches ? count : 0,
            targetReached = batches,
            unstable = batches && warmup * (count * cost) < minimumWarmupTicks,
            // Measured batches allocate 24 bytes per invocation, as an IL2CPP player cannot report.
            allocationCounter = allocationPlayer ? "frame" : scenario == "steady-no-allocations" ? "unavailable" : "thread",
            trackedMemoryDeltaBytes = profile.GetProperty("trackedMemory").GetBoolean()
                ? Enumerable.Range(0, measured).Select(i => (i - 3) * 4096L).ToArray() : [],
            pilot,
            warmup = Enumerable.Range(0, warmup).Select(_ => Batch(count, count * cost)),
            confirmation = batches ? new[] { Batch(count, count * cost) } : [],
            // The steady-harness scenario makes delegate dispatch half of the measured cost.
            harness = Enumerable.Range(0, batches ? 3 : 0).Select(_ => Batch(count, scenario == "steady-harness" ? count * cost / 2 : count)),
            measured = Enumerable.Range(0, measured).Select(i => Collected(count,
                scenario == "steady-front-loaded" && i < measured / 2 ? count * cost * 12 / 10 : count * cost)),
        });
        foreach (var field in batch.EnumerateObject()) payload[field.Name] = JsonSerializer.SerializeToNode(field.Value);
    }
    File.WriteAllText(path + ".tmp", payload.ToJsonString());
    File.Move(path + ".tmp", path + ".result");
    return error.Length == 0 ? 0 : 2;
}
