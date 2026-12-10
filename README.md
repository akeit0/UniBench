# UniBench

UniBench measures steady-state CPU workloads and fresh-process startup in Unity standalone players. Workloads run on the player's main thread. The desktop CLI retains ordered observations and summarizes independent launches.

Benchmark builds are opt-in. The runtime, ECS integration and bundled benchmark assemblies compile only when `UNIBENCH` is defined. `unibench build` supplies it for the player it builds in its private project copy. Ordinary builds omit the benchmark hooks.

## Build from a Unity project

Install the Unity CLI on your PATH and the editor patch named in the project's `ProjectSettings/ProjectVersion.txt`. Use a licensed editor with the intended standalone build module. From this checkout, the following PowerShell commands diagnose a project, build it, and list the cases available in the resulting player.

```powershell
$cli = "src/UniBench.Cli"
dotnet run -c Release --project $cli -- doctor --project "C:/work/My Game" --target win-x64
$manifest = dotnet run --no-build -c Release --project $cli -- build --project "C:/work/My Game" --target win-x64 --backend il2cpp
if ($LASTEXITCODE -eq 0) {
    $build = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
    dotnet run --no-build -c Release --project $cli -- list --player $build.player --headless
}
```

On macOS, the same flow builds natively with `--target macos-arm64`. This example uses `jq` to read the manifest.

```sh
cli=src/UniBench.Cli
dotnet run -c Release --project $cli -- doctor --project "$HOME/work/My Game" --target macos-arm64
manifest=$(dotnet run --no-build -c Release --project $cli -- build --project "$HOME/work/My Game" --target macos-arm64 --backend mono) &&
    dotnet run --no-build -c Release --project $cli -- list --player "$(jq -r .player "$manifest")" --headless
```

`doctor` emits JSON with the pinned and selected editor, release-player variations, architecture and toolchain. Filter it with `--backend mono`, `il2cpp` or `coreclr`. A candidate has the detected prerequisites. An unavailable lane includes a reason. A filtered unavailable lane returns a failing exit code. The two targets are `win-x64` and `macos-arm64`. For example, to try CoreCLR with an installed alternate editor, pass `--editor-version 7000.0.0a23 --backend coreclr` to both commands.

`build` copies `Assets`, `Packages`, `ProjectSettings` and local file dependencies to a temporary workspace. It uses the project's UniBench dependency when present and supplies the bundled UPM package otherwise. The build runs `unity pipeline install` in that copy, followed by `unity run --command unibench_build`. It uses the enabled project scenes in order, or creates one empty scene for a project with no enabled scenes. Projects that read custom build inputs from outside the copied directories need to make those inputs available to their build scripts. [Unity Pipeline package](https://docs.unity.com/en-us/unity-cli/unity-pipeline/unity-pipeline-package)

Each invocation writes its player, editor log and Pipeline logs to a unique directory under `--out` (default `artifacts`). On success stdout contains the path to `build.json`. The manifest records the CLI version, build GUID, backend, architecture, scenes and editor version. A compatible local player must return matching metadata during a headless catalog probe to earn `verified`. A cross-build receives `built` after checking the build report and executable architecture. The build timeout defaults to 1,800 seconds.

Repeated builds reuse Unity’s `Library` by default. The cache key includes the absolute project path, selected Unity patch, target and backend. Each build stages fresh project and local package inputs, so edits and deletions reach the next player. Concurrent builds using the same entry wait within the build timeout. A failed or interrupted Unity build discards its working Library.

Use `--cache-dir DIRECTORY` to choose persistent storage on a CI worker, or `--no-cache` for a clean build in a disposable workspace. The default root is the current user’s local application data directory under `UniBench`. The `libraryCache` field in `build.json` records the entry directory and whether the build was `cold`, `reused`, or `disabled`. To reclaim space, delete the entry directory when its builds have finished.

### Player settings

Settings that change generated code or the collector can be set for one build without editing the project. `build`, and `run` or `list` with `--project`, accept:

| Option | Values | Effect |
|---|---|---|
| `--il2cpp-config` | `debug`, `release`, `master` | IL2CPP C++ compiler configuration. `master` adds link-time optimization. `debug` is much slower. |
| `--il2cpp-codegen` | `speed`, `size` | IL2CPP code generation, `OptimizeSpeed` or `OptimizeSize` (fewer generic specializations). |
| `--stripping` | `disabled`, `minimal`, `low`, `medium`, `high` | Managed stripping level. |
| `--incremental-gc` | `on`, `off` | Mono and IL2CPP incremental garbage collection. Changes collection pauses and adds write barriers. |

They apply to the private project copy only. Unset options keep the project's values. IL2CPP options with another backend, or `--incremental-gc` with CoreCLR, are errors rather than ignored. The editor stamps the settings each player was built with, and `build` fails if one differs from the request, for example because a build profile overrides it. Every summary ends with a line such as `Settings: il2cpp release player, release scripts, IL2CPP Master OptimizeSpeed, stripping Low, incremental GC disabled, Burst enabled`. Markdown reports list the same settings, as columns when they differ between rows, so two builds with different settings compare side by side:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --il2cpp-config release --case chunks.generate/v1 --out artifacts/release
unibench run --project path/to/UnityProject --backend il2cpp --il2cpp-config master --case chunks.generate/v1 --out artifacts/master
unibench report artifacts/release/run-*/run.json artifacts/master/run-*/run.json --md
```

Reports flag timings that do not represent a shipped release player: `[development player]`, `[scripts compiled without optimizations]`, `[IL2CPP Debug configuration]`, `[Burst safety checks]` and `[profiler recording]`. A comparison treats every recorded setting as a condition and refuses to mix them unless `--allow-change` names the setting, for example `--allow-change il2cppCompilerConfiguration` to test Master against Release. The names are `il2cppCompilerConfiguration`, `il2cppCodeGeneration`, `managedStrippingLevel`, `incrementalGc` and `burstSafetyChecks`.

## Run the steady-state sample

The Unity package ID is `com.akeit0.unibench`.

In Unity Package Manager, choose **Install package from git URL** and enter the package path in this repository:

```text
https://github.com/akeit0/UniBench.git?path=Packages/com.akeit0.unibench
```

Or add it to `Packages/manifest.json`. Append `#` and a release tag to pin a version, and use the CLI from the same release, because the CLI reads only players built with its own protocol version.

```json
{
  "dependencies": {
    "com.akeit0.unibench": "https://github.com/akeit0/UniBench.git?path=Packages/com.akeit0.unibench"
  }
}
```

Open the package's **Samples** tab, import **Chunk Generation**, and use `unibench build` as shown above. From this checkout, use the .NET 10 SDK to list the built catalog and run the sample. Substitute your player executable or macOS app bundle.

```sh
dotnet run -c Release --project src/UniBench.Cli -- list --player "build/My Game.exe" --headless
dotnet run -c Release --project src/UniBench.Cli -- run --player "build/My Game.exe" --case chunks.generate/v1 --headless
dotnet run -c Release --project src/UniBench.Cli -- report "artifacts/run-<id>/run.json"
```

The sample fills a 256-cell chunk and checks its checksum. The default profile runs five fresh processes with 20 measured batches each. Each launch calibrates to a 10 ms batch, warms up for at least 500 ms of timed work and eight batches subject to a two-second workload budget, then checks the batch size again. Before each measured and empty-harness batch, the player runs a full garbage collection outside the timer, as BenchmarkDotNet does between iterations, so garbage from setup or an earlier batch cannot trigger a collection inside the next one. The summary gives the median batch cost per launch and the median of those launch medians. Each raw batch retains elapsed ticks, invocation count, generation-zero collection count and its final result. The report flags calibration limits and observed drift. [Sampling protocol](docs/design.md#steady-state-protocol)

Use `--target-ms`, `--warmup-ms`, `--warmup-batches`, `--batches` and `--launches` to change the profile. `--out` selects the evidence directory and `--timeout` bounds each player process. `--cooldown-ms` idles before each launch so clocks and temperatures settle between processes. The pause is recorded, and comparisons require it to match. A failed validator produces a nonzero exit and a partial run with an error.

### Author a case

Import the **Benchmark Assembly** sample and put your registration scripts and benchmark-only helpers beside `Game.Benchmarks.asmdef`. Add references to the game assemblies containing the code you want to measure. For an existing benchmark asmdef, add `UNIBENCH` to its define constraints and match the template's platforms. For registrations in `Assembly-CSharp`, wrap the whole benchmark file, including `using UniBench;`, in `#if UNIBENCH && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)` and `#endif`. [Assembly template](Packages/com.akeit0.unibench/Samples~/BenchmarkAssembly/Game.Benchmarks.asmdef)

When upgrading, apply the constraint to sample copies already imported under `Assets`, or replace them with the current samples. For a custom build script, append `UNIBENCH` to `BuildPlayerOptions.extraScriptingDefines` for the benchmark build. For manual builds, use a dedicated benchmark Build Profile with that scripting define. Keep it out of the shared Player Settings used by shipping builds.

Register from a `BeforeSceneLoad` callback in an assembly compiled into the benchmark player. Check `BenchmarkSuite.IsRequested` so only catalog and steady-state launches subscribe. Generated benchmarks do this automatically. Give parameter variants distinct case IDs. [Complete sample](Packages/com.akeit0.unibench/Samples~/ChunkGeneration/ChunkBenchmark.cs)

```csharp
[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
private static void Register()
{
    if (BenchmarkSuite.IsRequested) BenchmarkSuite.Configure += Configure;
}

private static void Configure(BenchmarkSuite suite) =>
    suite.Case("chunks.generate/v1", parameters: CaseParameters.Of(("cells", Cells), ("seed", Seed)), unit: "chunk")
        .SetupEachBatch(() => new byte[Cells])
        .Measure(Generate)
        .Expect(1935803248u);
```

Every kind of case follows the same rules:

- A case is registered as soon as it is defined: by `Measure` for a batch case, by `Frames` or `Operation`, or by `Baseline` or `Add` in a group. There is no closing call. A `Case` without `Measure`, or an `Operation` without `Run`, fails the catalog with a message saying which call is missing.
- `Setup` runs once per launch, like BenchmarkDotNet's `[GlobalSetup]`. A batch fixture rebuilt before every batch uses `SetupEachBatch`.
- `Validate` and `Expect` are optional. They check the result after the work and fail the launch with the observed value.
- Batch work takes `operationsPerInvoke`, then `unit`. In a group the argument after the work is always a predicate, so name the others: `.Add("Linq", work, operationsPerInvoke: 1000)`. A positional count does not compile.

`CaseParameters.Of` formats typed values as `cells=256,seed=17` with the invariant culture, so the recorded parameters come from the same constants the workload uses. A plain string also works if it has the same `name=value,...` form. Registration rejects anything else, such as `"1000"`, which is usually a count meant for `operationsPerInvoke`. For a workload without a fixture, pass a parameterless method directly to `Measure`. For example, if `ComputeChecksum()` returns a `uint`, register it with `suite.Case("checksum/v1").Measure(ComputeChecksum).Expect(1935803248u)`. Use `Expect(value)` for default typed equality or `Validate(predicate)` for a custom check such as a floating-point tolerance. Both check the final result after each workload batch. A predicate can also throw to explain the failure. Work without a result can be a synchronous `Action`. Registration rejects `async void` callbacks. Use `Operation` with a callback that returns an awaitable for asynchronous work. Registration rejects a `Task`, `Awaitable`, coroutine, `AsyncOperation` or deferred `IEnumerable` result, because the batch would time only starting it: return `.Count()`, `.Sum()` or `.ToArray()`, or use `Operation` for asynchronous work. `[Benchmark]` methods get the same checks at compile time (UB0006, UB0010).

`SetupEachBatch` creates one fixture per batch. Use a reference type for mutable state shared by invocations. Value-type fixtures pass by value. Chain `.Teardown(...)` after it for resources that need disposal. The timed loop calls the typed workload and consumes each returned value. After timing, the runner validates the final value and records its invariant string representation. Set `operationsPerInvoke` when one call completes several units of work. The empty-harness diagnostic uses the same delegate dispatch and consumer. Its cost stays in the reported measurement. Reports flag a launch when the empty harness exceeds 20% of the measurement, which means the workload is too small to time apart from its call overhead. With a fresh fixture per batch, or none, they also flag a launch whose final result differs between batches. That usually means the workload changes state that later calls read, so the work per call depends on the calibrated batch size. Use `Setup` with `.ResetEachBatch(...)` when the state should carry within a launch.

Use `Setup` for a fixture that is expensive to construct. It runs before the first pilot batch of each fresh player process. `.ResetEachBatch(...)` runs before every batch, including the three empty harness batches. `.Teardown(...)` runs once after the final batch or when reset, measurement, or validation throws. Both are named methods that follow `Setup`, so a reset cannot land in the teardown slot.

```csharp
suite.Case("buffer.checksum/v1")
    .Setup(CreateBuffer)
    .ResetEachBatch(buffer => buffer.RestoreInput())
    .Teardown(buffer => buffer.Dispose())
    .Measure(buffer => buffer.ComputeChecksum())
    .Validate(checksum => checksum == ExpectedChecksum);
```

Calibration and warmup charge only the ticks in the timed workload loop. Setup, reset, validation and teardown still count toward the player’s `--timeout`. Calibration changes how many calls share a batch, so choose inputs whose cost per call stays representative across batch sizes. For workloads that intentionally accumulate state, document the starting state and the sequence being measured. The saved fixture mode must match for a batch comparison.

### Compare implementations

To compare several ways of doing the same work, in the style of BenchmarkDotNet, put attributes on a class. The package's source generator registers one case per method and parameter combination at compile time. It calls the methods directly, without reflection, so IL2CPP stripping keeps them. It runs on assemblies that reference `UniBench.Runtime`. [Complete sample](Packages/com.akeit0.unibench/Samples~/CompareImplementations/SumBenchmarks.cs)

```csharp
[BenchmarkGroup("Sum", Unit = "element", OperationsPerInvokeFrom = nameof(Length))]
public class SumBenchmarks
{
    [Params(1_000, 100_000)] public int Length;
    private int[] values;

    [GlobalSetup] public void Setup() { /* fill values with Length numbers */ }

    [Benchmark(Baseline = true)] public long ForLoop() { /* ... */ }
    [Benchmark] public long Foreach() { /* ... */ }
    [Benchmark] public long Linq() => values.Sum(v => (long)v);
}
```

Each case ID is the group, the method and the parameters, for example `Sum.Linq(Length=1000)`. The group defaults to the class name. Build the project and run them all in one command:

```sh
unibench run --project path/to/UnityProject --filter "Sum.*"          # Mono player for this machine
unibench run --project path/to/UnityProject --backend il2cpp --filter "Sum.*" --quick
```

`--project` builds with the Library cache, then runs the new player. `--player` takes a built player or the `build.json` that `unibench build` prints. `--quick` runs one launch of five batches after a short warmup, to check code while you work. Use the defaults for numbers you keep.

A suite run ends with a Markdown table like BenchmarkDotNet's. Rows of a group sit together, parameters in numeric order and the baseline first. Ratio divides each median by its group's baseline median for the same parameters, player build and environment. If several baseline runs match, the report flags the ambiguity and omits those ratios. Allocated is the managed memory allocated per unit, like BenchmarkDotNet's memory diagnoser. A CoreCLR player counts the measuring thread itself. Mono and IL2CPP release players cannot count allocations, so add `--allocations`:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --allocations --filter "SumBenchmarks.*"
```

It also builds an allocation player: a development player, for the profiler's `GC Allocated In Frame` counter, whose scripts are compiled as release. Unity compiles a development player's scripts without optimizations, which can change what they allocate, so the build swaps in a release compilation before packaging and IL2CPP. Times still come from the release player. The allocation player runs one short launch per batch case, and the count covers every thread, so the smallest batch is reported. With prebuilt players, make one with `unibench build ... --allocations` and pass it as `--allocation-player`. Frame and operation cases show gen0 collections as flags instead. Every method should compute the same answer, so the table flags a case whose final result differs from the baseline's.

To measure the change in memory held during each batch, add `--tracked-memory`. For example:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --tracked-memory --filter "SumBenchmarks.*"
```

This builds the allocation player automatically. With prebuilt Mono or IL2CPP players, pass both `--allocation-player PLAYER` and `--tracked-memory`. The **Unity tracked memory delta** column shows the median signed change in Unity's process-wide `Total Used Memory`, in bytes per measured allocation-player batch. The reads bracket the workload after setup and before validation and teardown. A release of previously held memory can produce a negative delta. Allocating and freeing within the loop can produce zero. Other threads can contribute to the change. The allocation launch in `run.json` stores every delta in batch order alongside the invocation count.

`OperationsPerInvokeFrom` names an integer `[Params]` member whose value is the units of work in one call, so times stay per element at every length. On `[BenchmarkGroup]` it applies to every method. `[Benchmark]` also takes `OperationsPerInvoke`, a constant that overrides it, `Unit` and `Expected`, a constant the final result must equal.

Each case still runs in its own fresh processes. One instance is created per launch. Setup and cleanup hooks must be synchronous void methods. Parameters are set first, then `[GlobalSetup]` runs. `[IterationSetup]` runs before every batch, outside the timed loop, and `[GlobalCleanup]` runs after the last batch. Benchmarks are public or internal, parameterless instance methods. They can return a value or `void`, and can come from an abstract base class. An override inherits `[Benchmark]`, `[Params]` and the setup attributes of the member it overrides. The generator reports compile errors for unsupported shapes, such as static, generic or `async` methods, more than one baseline, a read-only `[Params]` member, a null, empty or repeated `[Params]` value or one containing `,` or `=`, or a blank `Unit`. A registration that throws at startup fails the catalog with the name of the method that registered it. Asynchronous work belongs in an operation case.

Without attributes, the same registration is available from `Configure`:

```csharp
suite.Group("Sum", CaseParameters.Of(("Length", 1000)), unit: "element")
    .Setup(() => CreateValues(1000))
    .Baseline("ForLoop", ForLoop, operationsPerInvoke: 1000)
    .Add("Linq", values => values.Sum(v => (long)v), Expect.Equal(12345L), operationsPerInvoke: 1000)
    .Add("Clear", values => Array.Clear(values, 0, values.Length), operationsPerInvoke: 1000); // no result
```

The ratios in a suite table are descriptive: each case's launches run separately, one case after another. To gate a change with a confidence interval, build the two variants into separate players and use `compare`, which runs them in randomized pairs.

### Benchmark ECS systems

With `com.unity.entities` installed, the package compiles `UniBench.Entities`. Entities 1.x from the registry and the version built into Unity 6.6 and later both work. `BenchmarkWorld` is a private world that updates only the systems you list, using a fixed time step. Each `Tick` runs one `World.Update` and completes every job it scheduled, so the measurement includes the work and not only its scheduling. Mark the systems `[DisableAutoCreation]` so the default world does not also run them. List any system they depend on, such as an entity command buffer system. Import the **Entities Crowd** sample for a Burst-compiled `IJobEntity` over 10,000 entities.

```csharp
suite.Case("entities.crowd.move/v1", parameters: "entities=10000,dt=0.25", unit: "tick")
    .Setup(Create)
    .Teardown(world => world.Dispose())
    .Measure(world => world.Tick())
    .Validate(Moved);
```

The sample creates its world and 10,000 entities once per launch. Each invocation advances the same crowd by one fixed step. Validation checks positions against cumulative ticks since world creation.

Every player reports whether Burst is `enabled`, `disabled` or `absent`. The report shows it next to the backend. A comparison refuses to mix Burst states unless you declare `--allow-change burst`, which is how to measure a Burst on/off experiment.

Opted-in desktop players carry their IL2CPP compiler configuration, IL2CPP code generation mode, managed stripping level and incremental GC setting in their player data. These settings travel with a copied player and appear in `build.json`, startup runs and steady-state runs. `report --md` displays the settings together. An inapplicable setting reads `not-applicable`. When Burst is active, player safety checks read `unknown`. A player that cannot find its build stamp reports `unrecorded`.

### Measure frames

Some costs exist only inside Unity's frame loop, such as `MonoBehaviour.Update` across many objects, physics, animation, the default ECS world or a whole scene. Register those with `Frames`. The player runs real frames and timestamps every top-level phase of the player loop, so each frame records its total and a per-phase breakdown. This works in release players without the profiler. The scope picks what reports and comparisons gate on: `FrameScope.Frame` for the whole frame, or one phase such as `Update` or `FixedUpdate`. [Complete sample](Packages/com.akeit0.unibench/Samples~/MonoBehaviourCrowd/CrowdFrames.cs)

```csharp
suite.Frames("monobehaviour.crowd.update/v1", parameters: "objects=5000", scope: FrameScope.Update)
    .Scene("Crowd")              // optional: load a scene from the build's scene list first
    .Setup(Spawn)                // an Action, or a coroutine that can span frames
    .Validate(AllUpdatedTogether);
```

Each frame advances a fixed amount of game time through `Time.captureDeltaTime`, by default `Time.fixedDeltaTime`. Every frame then runs exactly one fixed update and simulates the same work on every machine. Change it with `SimulatedDeltaTime`. Vsync and the target frame rate are turned off, and time spent between frames is excluded. Setup runs after the scene loads, warmup frames follow, and then the measured frames. The defaults are 120 warmup and 600 measured frames per launch. Change them with `--warmup-frames` and `--frames`.

A frame sample is main-thread time from the start of the first phase to the end of the last. With graphics, `PostLateUpdate` includes rendering submission and any wait for the GPU or render thread. Run with `--headless` to keep rendering out of the measurement. The report gives each launch's median, 95th percentile and maximum for the scope, plus the median of every phase. It flags frames over twice the median, frames with gen0 collections, and any variation in fixed steps per frame. It also prints the median time between frames, which the frame total excludes, and flags a launch when that time exceeds a quarter of the median frame. A frame or operation case fails if Unity logs an exception while it runs. Each launch's median feeds `compare` as for batch cases.

### Measure operations across frames

Scene loads, asynchronous instantiation, asset loads and async methods finish frames after they start. Register them with `Operation`. Each launch runs the operation several times in sequence, 10 by default (change with `--operations`). A sample is the time from the call until the operation completes. `Run` accepts an `AsyncOperation`, an `Awaitable`, a `Task` or a coroutine-style `IEnumerator`, which also covers handles that implement `IEnumerator`. The first three are timestamped by their completion callback. A coroutine is observed at the end of each frame, which limits it to frame resolution. The run records which applies. [Complete sample](Packages/com.akeit0.unibench/Samples~/AsyncInstantiate/InstantiateOperations.cs)

```csharp
suite.Operation("level.load/v1", scope: OperationScope.Warm)
    .Run(() => SceneManager.LoadSceneAsync("Level", LoadSceneMode.Additive))
    .After(() => SceneManager.UnloadSceneAsync("Level"))   // not measured; runs between operations
    .Validate(() => SceneManager.GetSceneByName("Level").isLoaded);
```

The first operation in a launch runs cold within the process, while later ones can reuse loaded assets and warmed code. Reports show the first operation separately from the warm median, plus the frames each operation spanned. `OperationScope.Warm` gates comparisons on the median of the rest of the launch and needs at least two operations. `OperationScope.First` gates on the first operation, which is what a player feels on a first load. Use more launches for `First`, because each launch contributes one cold sample. Vsync and the target frame rate are turned off. `Application.backgroundLoadingPriority` affects asynchronous loading speed, so it is recorded and must match in a comparison. Set it in `Setup` to test another priority.

## Compare a baseline and candidate

For a CI gate, build both players first and run them on the same machine. This example compares chunk generation over 12 fresh-process pairs with a 5% practical slowdown threshold and 95% requested confidence. Replace the player paths with the `player` values from your build manifests. Use `--startup` in place of `--case ID` for process startup.

```sh
unibench compare --baseline-player "baseline/Game.exe" --candidate-player "candidate/Game.exe" --case chunks.generate/v1 --blocks 12 --threshold-percent 5 --confidence 0.95 --headless --ci --json
```

The command randomizes which player runs first in each block. It writes the plan before launching either player and records the seed, order, threshold, and outcomes alongside the raw samples. Its evidence directory contains `baseline/run.json`, `candidate/run.json` and `comparison.json`. To replay the decision offline, pass the two run files in baseline–candidate order.

```sh
unibench compare baseline/run.json candidate/run.json --ci
```

The effect is candidate time divided by baseline time. For example, **1.12× means 12% slower**. Each steady-state process contributes its median batch time per operation. Each startup process contributes one launch time. The paired estimate exponentiates the median log ratio. The interval uses binomial order statistics across blocks. Reports include both arms' launch failures, quality warnings and differences in recorded settings. [Statistical method](docs/design.md#evidence-uncertainty-and-comparisons)

| CI exit | Meaning |
| --- | --- |
| `0` | The upper confidence bound is at or below the practical threshold. The verdict is `improvement` when the whole interval is faster than the mirrored threshold (below 1/1.05 for 5%), and `no-regression` otherwise. |
| `1` | Input error, incompatible settings, failed launch or incomplete run. |
| `2` | Regression. The lower confidence bound exceeds the threshold. |
| `3` | No decision. The interval crosses the threshold, there are too few blocks, or the runs lack a paired design. |

Two independently collected `run.json` files support a descriptive ratio of medians. A confidence interval for paired effects requires launches collected in the same randomized experiment. Five pairs are insufficient for a finite two-sided 95% interval. Six pairs support the full observed range. Larger experiments can give narrower intervals. Pass `--interval wilcoxon` to use the Hodges–Lehmann estimate and Wilcoxon signed-rank interval instead of the sign interval. It assumes the log ratios are roughly symmetric, which launch-to-launch noise usually is, and gives a noticeably narrower interval for the same number of blocks, so fewer launches reach a decision. It supports up to 2,000 blocks and is recorded in the gate like the threshold. Without `--ci`, valid descriptive, inconclusive and regression reports exit zero.

For an intentional backend, Burst or Unity patch change, declare it before collection with `--allow-change` and any of `backend`, `burst`, `unity` and the player settings above, for example `--allow-change backend,unity`. Different build GUIDs are expected. Changes in case identity, parameters, operation count, measured profile, graphics mode, hardware or other recorded conditions block a verdict. Replay uses the recorded policy.

### Run and compare a suite

```sh
unibench run --player Game --all
unibench run --player Game --case chunks.generate/v1 --filter 'monobehaviour.*'
unibench compare --baseline-player GameA --candidate-player GameB --all --blocks 12 --ci --md
unibench report "artifacts/run-<id>/suite.json" --md
unibench compare "artifacts/compare-<id>/baseline/suite.json" "artifacts/compare-<id>/candidate/suite.json" --ci --json
```

Repeat `--case ID` for exact IDs or `--filter GLOB` for case-sensitive patterns. Quote patterns so the shell passes `*` and `?` to UniBench. Exact IDs and filters can be combined. Each matching ID runs once in ordinal order. `--all` selects the whole catalog. A live suite comparison checks the selected IDs on both players before measurement. An unmatched selector or a difference in the selected sets exits with code 1.

Each case uses fresh player processes and its own randomized pairs. UniBench fixes the family size at the number of selected cases before the first measurement. For three cases at 95% family confidence, each two-sided interval gets one third of the 5% error budget. Use `--family-size N` to reserve a larger family across several CI jobs. A smaller value is rejected. Six blocks can produce a 95% interval for one case. Three cases at the same family confidence need at least seven blocks each.

Keep each `suite.json` with its numbered case directories. You can move the whole directory and replay it. Comparing two independently collected run suites gives descriptive effects. The two arm indexes from a live comparison replay the paired intervals and CI verdict.

A single `--case ID` keeps the existing single-run output. A filter or `--all` produces a suite index even when just one case matches.

A failed case keeps its evidence and collection continues with the remaining cases. Suite CI returns 1 for invalid, incomplete or incompatible evidence, otherwise 2 for any regression, otherwise 3 for any undecided case. Exit 0 requires every case to pass.

Build settings also participate in this check. For example, a Release versus Master IL2CPP comparison exits with code 1 unless the experiment declares `--allow-change il2cppCompilerConfiguration`. Other setting names are `il2cppCodeGeneration`, `managedStrippingLevel`, `incrementalGc` and `burstSafetyChecks`. A declared backend or Burst change covers settings that become inapplicable with that change. A difference in stripping level requires its own declaration. The player probes whether Burst compiled safety checks into its code. If an enabled Burst player cannot verify the setting, the comparison requires an explicit `--allow-change burstSafetyChecks`.

## Share results

Text reports pick a unit for each group of related values, from ns, µs, ms and s. A median and its range, or the two arms of a comparison, share one unit. Evidence files keep raw ticks, and `--json` output stays in nanoseconds or milliseconds as recorded.

For a pull request or wiki page, `report --md` prints a Markdown summary of one or more runs, in the style of BenchmarkDotNet. Settings shared by every run go in the environment block. Settings that differ, such as backend or Unity version, become columns. `compare ... --md` prints the verdict as a table with the recorded differences and warnings.

```sh
unibench report artifacts/run-*/run.json artifacts/startup-*/run.json --md
```

````
```
UniBench 0.1.0
Host OS: macOS 27.2.1
Host architecture: Arm64
CPU: Apple M4
Unity: 6000.6.11f1
Backend: mono
Burst: enabled
Headless: yes
```

| Case                          | Parameters             | Kind       | Scope  |             Median |        Min |         Max | Launches |           Samples |
|-------------------------------|------------------------|------------|--------|-------------------:|-----------:|------------:|---------:|------------------:|
| monobehaviour.crowd.update/v1 | objects=5000           | frames     | Update |     1.144 ms/frame |   1.143 ms |    1.145 ms |        2 |         60 frames |
| objects.instantiate-async/v1  | copies=1000,children=8 | operations | Warm   | 5.646 ms/operation |   5.559 ms |    5.734 ms |        2 | 2 of 3 operations |
| startup                       |                        | startup    |        |        1091.176 ms | 772.249 ms | 1410.103 ms |        2 |          1 launch |
````

Median, Min and Max are taken over launch medians, because each launch is one fresh process. A flag raised by only some launches shows how many, for example `[calibration target missed] ×1`.

## Run a startup benchmark

1. In your Unity project, add the package from its git URL, as described in [Run the steady-state sample](#run-the-steady-state-sample).
2. Use `unibench build` with the intended scenes, backend and release settings. For a manual benchmark build, enable `UNIBENCH` in its dedicated Build Profile.
3. From the UniBench repository, run the CLI using the .NET 10 SDK. Replace the player path with your own.

```sh
dotnet restore src/UniBench.Cli --locked-mode
dotnet run -c Release --project src/UniBench.Cli -- startup "build/My Game.exe" --launches 10
```

On macOS, pass the `.app` bundle or its inner executable. Add `--headless` for a separate `-batchmode -nographics` experiment. `--timeout` sets the per-launch deadline in seconds. The CLI prints the path to `run.json` and stores a Unity log for each process in the same directory. Replay a run on a machine with .NET using its actual path.

```sh
dotnet run -c Release --project src/UniBench.Cli -- report "artifacts/startup-<id>/run.json"
```

To use the shorter `unibench` command locally, pack and install the tool from this checkout.

```sh
dotnet pack src/UniBench.Cli -c Release -o artifacts/packages
dotnet tool install UniBench.Cli --version 0.1.0 --add-source ./artifacts/packages --tool-path ./artifacts/tools
./artifacts/tools/unibench --help
./artifacts/tools/unibench --version
```

Each `run.json` and `build.json` records the CLI version in its `tool` field, including the source commit when built from a git checkout.

Steady-state run schema 1 records the measured quantity in `metric`. Batches use `steady-state-batch-ns-per-operation`, frames use `player-loop-ns-per-frame`, and async operations use `async-ns-per-operation`. The case records the logical batch unit, measured frame phase, or First/Warm operation scope. A snapshot uses `steady-state-pending` until the first successful measurement. Startup runs use schema 1 and the launch-to-receipt metric. The CLI reads only the current schemas and steady-state player protocol 1, and every recorded field is required. Rerun a player built with an older package instead of replaying its files.

### What a sample means

The host reads its monotonic clock immediately before starting the player and again when it observes the probe's loopback marker from Unity's `AfterSceneLoad` callback. Launch, engine initialization, marker delivery and host scheduling all contribute to that interval. A playable menu or a presented frame requires a separate endpoint.

Each trial gets a fresh process. OS file caches, shaders and persisted game data can carry over. Results preserve the first launch and trial order so you can inspect a slow first observation. A timeout, early exit or invalid handshake leaves a partial run and produces a failing exit code. [Measurement protocol](docs/design.md#cold-starts)

## Compatibility and verification

Rows marked *Protocol 1* passed `validation/smoke.py` with steady-state protocol 1, startup schema 1 and this release's package. Each such run built native players through Unity Pipeline and checked startup, batch, frame and async operation cases, generated `[Benchmark]` groups, failure fixtures, player settings, a paired suite comparison and offline replay. Mono and IL2CPP runs also built an allocation player and checked allocation counts and Unity tracked memory deltas. CoreCLR players counted allocations themselves.

| Platform | Unity version | Player backend | Verification |
| --- | --- | --- | --- |
| Windows x64 | 6000.3.28f1 | Mono, IL2CPP | Protocol 1. Native builds without Entities or Burst. |
| Windows x64 | 6000.6.11f1 | Mono, IL2CPP | Protocol 1. Native builds with built-in Entities 6.6.0 and Burst 2.0.0 enabled (`--entities`). Mono also passed without Entities, with integrated Burst enabled. |
| Windows x64 | 7000.0.0a23 | CoreCLR | Protocol 1. Native builds with the alpha editor, with and without Entities 7.0.0. Both players reported integrated Burst enabled. Unity 7000 rejects `--stripping low`; use `minimal` or higher. |
| macOS arm64 | 6000.3.28f1 | Mono | Earlier protocol only. A Pipeline cross-build passed native startup, steady-state and offline replay on Apple silicon. Not yet rerun on protocol 1. |
| macOS arm64 | 6000.6.11f1 | Mono, IL2CPP | Earlier protocol only. A native build on Apple silicon passed `validation/smoke.py`, including built-in Entities 6.6.0 with Burst 2.0.0. Not yet rerun on protocol 1. |
| Windows x64 | 6000.6.11f1 | Mono | Earlier protocol only. Cross-built on macOS with status `built`. The build report and x64 executable were checked. The player was not launched. |
| macOS arm64 | CoreCLR-capable editor | CoreCLR | Native build and execution pending. |

Reproduce the integration check with Python 3, the .NET 10 SDK, the Unity CLI and a licensed Unity editor with the selected desktop build module and toolchain. The script exercises `doctor` and `build`, checks source-project and local-package hashes, measures startup, lists the catalog and runs the steady-state sample. It verifies the backend, checksum, offline median, fixture resets, slow and allocating workloads, and failure reporting. For Mono and IL2CPP it also builds an allocation player and checks its exact counts. Results go to a unique directory under `artifacts`.

```sh
python validation/smoke.py --editor-version 6000.3.28f1 --backend il2cpp
python validation/smoke.py --editor-version 7000.0.0a23 --backend coreclr
python3 validation/smoke.py --editor-version 6000.3.28f1 --backend mono
python3 validation/smoke.py --editor-version 6000.6.11f1 --backend il2cpp --entities
```

`--entities` adds the editor's built-in Entities package and the Entities Crowd sample. On an editor without a built-in Entities package, pass a registry version, such as `--entities 1.4.2`.

Run `python validation/opt_in.py --editor-version 6000.6.11f1 --entities 6.6.0` to build a normal Mono player and a benchmark Mono player from the same project through Unity Pipeline. The check inspects both players' assemblies, launches the normal game with both benchmark request variables set, then checks startup, catalog discovery and a measured case in the benchmark player.

Run `python validation/build_cache.py --backend mono --editor-version 6000.6.11f1` to check cold and warm Pipeline builds. The test removes a registration, edits a local package and runs the updated case in the second player. Select another installed backend and editor patch to repeat the check.

For faster checks without Unity, run the protocol scripts with Python 3 and the .NET 10 SDK on Windows or macOS. They use a fake player, `validation/PlayerFixture`, that speaks both protocols with deterministic timings. The **CI** workflow runs them on every push and pull request.

- `compare.py` replays synthetic paired runs through the statistical gate and its CI exit codes.
- `startup.py` exercises early exit after a successful launch, timeout before the marker, invalid metadata token and failure during shutdown. It also replays partial evidence and a run with a known median. Supply one or more build manifests to verify real players on the same host.
- `steady.py` checks the steady-state summary, rejection of a bad token, player errors, inconsistent batches, unknown cases and timeouts. It then runs a live paired comparison against a copy of the fixture that is 10% slower, and checks the verdict, the randomized schedule and offline replay.

```sh
python validation/compare.py
python validation/startup.py
python validation/steady.py
python validation/startup.py --build-manifest path/to/mono/build.json --build-manifest path/to/il2cpp/build.json
```

UniBench uses the BSD Zero Clause License. The CLI has no third-party package dependencies. [License](LICENSE)
