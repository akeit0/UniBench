# Run and author benchmarks

## Install the Unity package

The Unity package ID is `com.akeit0.unibench`.

In Unity Package Manager, choose **Install package from git URL** and enter the package path in this repository:

```text
https://github.com/akeit0/UniBench.git?path=Packages/com.akeit0.unibench#v0.2.0
```

Or add it to `Packages/manifest.json`. Use the CLI from the same release tag because the CLI reads only players built with its own protocol version.

```json
{
  "dependencies": {
    "com.akeit0.unibench": "https://github.com/akeit0/UniBench.git?path=Packages/com.akeit0.unibench#v0.2.0"
  }
}
```

For the [quick start](../README.md#try-one-comparison-with-020), import **Compare Implementations** from the package’s **Samples** tab. The following walkthrough uses a separate sample.

## Run the steady-state sample

Import **Chunk Generation** and [build a player](build.md). From this checkout, use the .NET 10 SDK to list the built catalog and run the sample. Substitute your player executable or macOS app bundle.

```sh
dotnet run -c Release --project src/UniBench.Cli -- list --player "build/My Game.exe" --headless
dotnet run -c Release --project src/UniBench.Cli -- run --player "build/My Game.exe" --case chunks.generate/v1 --headless
dotnet run -c Release --project src/UniBench.Cli -- report "artifacts/run-<id>/run.json"
```

The sample fills a 256-cell chunk and checks its checksum. Bare `run` estimates precision across fresh player launches with the auto profile. Runs with an explicit `--launches N` use N launches, twenty 10 ms target batches per launch and at least eight warmup batches spanning 500 ms unless overridden. Each launch rechecks its batch size after warmup. Before each measured and empty-harness batch, the player runs a full garbage collection outside the timer, as BenchmarkDotNet does between iterations, so garbage from setup or an earlier batch cannot trigger a collection inside the next one. The summary gives the median batch cost per launch and the median of those launch medians. Each raw batch retains elapsed ticks, invocation count, generation-zero collection count and its final result. The report flags calibration limits and observed drift. [Sampling protocol](design.md#steady-state-protocol)

Use `--target-ms`, `--warmup-ms`, `--warmup-batches`, `--batches` and `--launches` to change the profile. `--out` selects the evidence directory and `--timeout-seconds` bounds each player process. `--cooldown-ms` idles before each launch so clocks and temperatures settle between processes. The pause is recorded, and comparisons require it to match. On Windows, `--affinity MASK` pins every player launch to a set of logical processors, for example `--affinity 0xFFFF` for the first 16. Hybrid CPUs run the same code at different speeds on performance and efficiency cores: in one measurement, a loop took 0.27 ns per element on the performance cores of an i7-13700F and 0.74 ns on its efficiency cores. The CLI applies the mask to itself after any build and before the first launch, so each player inherits it from its first instruction. The CLI records its observed processor mask in hexadecimal on Windows, even when no mask was requested. Comparisons require matching values. An unavailable mask means the CLI cannot verify processor placement. A mask of one processor can starve Unity's own threads, so select a whole core type. A failed validator produces a nonzero exit and a partial run with an error.

### Choose a run length

| Mode | Collection | What the result answers |
| --- | --- | --- |
| `run --short` | One fresh process; 10 ms target batches, at least 6 warmup batches and 100 ms warmup, 5 measured batches. Within-launch counts and times can be overridden. | Did the case run and produce a plausible timing? |
| `run` | Three preliminary launches starting at 25 ms per batch, 250 ms and 6 batches of warmup, 15 measured batches. A separate fixed main run uses at least six fresh launches. | How precisely can we locate the median across launches of this build? |
| `compare --ci` | Fixed 12 pairs, 20 measured 10 ms target batches per batch case, minimum warmup of 500 ms and 8 batches. | Is a regression above the practical boundary supported in this fixed experiment? |

For a custom paired experiment, `compare --short` shortens each launch and `compare --auto --ci` plans a fresh main schedule from an independent pilot. Both use the same randomized AB/BA assignments and decision rule as the fixed comparison.

`--budget SECONDS` covers the entire live command across selected cases, including pilot, launches and cooldown; for `run --project` it includes any build. Auto modes default to 180 seconds. At expiry the collector cancels the active launch, retains partial evidence and returns 3. Process cleanup can finish after the deadline. A completed pilot can also decline to start a main run using its wall-time forecast. For CI a usable plan is saved even when the remaining budget is too small; pass that plan to `compare --plan` to reuse the design. Recheck its suitability when session noise changes.

`run --precision-percent 2` targets both ends of a two-sided 95% interval for the median of independent launch medians within a factor of 1.02 of the observed median. The pilot increases batch time if within-launch relative MAD exceeds the requested precision, and increases warmup if late warmup is unstable or the two measurement halves differ by more than that percentage. Main sample size uses the pilot log variance as a working model, capped at 200 launches. The final distribution-free order-statistic interval uses only the fixed main sample. The CLI reports both bounds and returns 3 if the precision or timing quality falls short. Each case saves the forecast and outcome in `auto.json`. Batch and warmup overrides pin those settings within automatic collection. Use `--launches N` to fix the process count. Editor runs use one process. The optional allocation player still supplies one separate diagnostic launch. To share the precision decision, pass `auto.json`, its sibling `run.json`, or the suite index to `report --format md`. Text and Markdown include the precision goal, 95% interval, verdict and reason for withholding a result. GitHub and Unity timing exports skip cases that stopped after preliminary measurement and require a precise result for each exported automatic case. A precise estimate is conditional on this workload, independent launches and a stable distribution.

For `compare --auto`, choose the practical regression boundary (`--threshold-percent 5`), total slowdown to detect (`--detect-percent 7`) and desired per-case power (`--power 0.8`). Set `--pilot-blocks` and `--max-blocks` to bound planning. Both arms keep the same pilot measurement settings in the main run. The CI result uses the balanced paired interval. Auto and new live CI comparisons withhold a workload verdict if calibration misses its batch target, warmup hits its stability limit, or the median empty-harness share in either arm reaches 80%. For an explicitly diagnostic fixed-length experiment use `--quality warn`. Replay with `compare A.json B.json` to inspect a diagnostic result. With `--ci`, diagnostic evidence returns `inconclusive` (exit 3). CI rejects a diagnostic plan before launching a player. The 80% cutoff is a diagnostic policy; measuring more batches cannot isolate the payload from a dominant harness. Frame and operation cases use their own sampling units.

For batch workloads, a persistent shift during the measured window can also withhold a verdict. Each launch compares its first and last half (at least two batches per half). If the medians differ by a factor greater than 1.10 in the same direction in a majority of the planned launches of either arm, the comparison reports `inconclusive`. One unusually noisy launch in a 12-pair run remains a diagnostic. A permanent quality failure or incompatible settings stop collection after a complete pair. The report retains the observed arm medians and comparable paired effects. CI also stops when enough observed ratios fall on each side of the slowdown boundary that every possible completed interval must cross it. A fixed comparison without `--ci` keeps measuring that interval. An early stop leaves the fixed-sample interval empty. A wall-time budget shorter than the required cooldowns stops collection before measurement. Preliminary launches remain available in text and Markdown reports and are omitted from GitHub and Unity exports.

For quick checks, `run --short --batches 1` or `run --launches 2 --batches 3` keeps the requested counts. Automatic precision and standard paired comparisons need at least four measured batches per launch to compare halves. With fewer, automatic runs stop after the pilot and paired comparisons stop after the first pair. Frame and operation cases have separate sample counts.

For a batch microbenchmark, `--target-ms 15 --measurement-ms 100 --warmup-ms 250` requests a 15 ms batch, seven measured batches per launch (100/15 rounded up), and a warmup minimum of 250 ms of timed work. The calibrated invocation count doubles, so a batch can exceed its target. The CLI prints the observed warmup and measured times. Process startup, setup and GC add wall time. Use `--batches` to choose an exact count instead. Both `compare` arms use the same fixed count. Choose `--blocks` independently for the number of launch pairs.

The text report shows the empty-harness median as a percentage of the measured median, and their signed difference per unit. A difference near zero or below zero can occur for a workload dominated by dispatch. The primary time and paired verdict use the full measured batches. [BenchmarkDotNet's pilot, warmup and overhead stages](https://benchmarkdotnet.org/articles/guides/how-it-works.html)

### Author a case

Import the **Benchmark Assembly** sample and put your registration scripts and benchmark-only helpers beside `Game.Benchmarks.asmdef`. Add references to the game assemblies containing the code you want to measure. For an existing benchmark asmdef, add `UNIBENCH` to its define constraints. Leave its platforms unrestricted, like the template: `UNIBENCH` alone decides where benchmarks compile, so platforms that UniBench adds later need no change to your asmdef. For registrations in `Assembly-CSharp`, wrap the whole benchmark file, including `using UniBench;`, in `#if UNIBENCH` and `#endif`. [Assembly template](../Packages/com.akeit0.unibench/Samples~/BenchmarkAssembly/Game.Benchmarks.asmdef)

When upgrading, apply the constraint to sample copies already imported under `Assets`, or replace them with the current samples. For a custom build script, append `UNIBENCH` to `BuildPlayerOptions.extraScriptingDefines` for the benchmark build. For manual builds, use a dedicated benchmark Build Profile with that scripting define. Keep it out of the shared Player Settings used by shipping builds.

Mark a public or internal static method with `[BenchmarkRegistration]` in a benchmark assembly. The generator makes it available to the Editor and the requested player catalog. Give parameter variants distinct case IDs. [Complete sample](../Packages/com.akeit0.unibench/Samples~/ChunkGeneration/ChunkBenchmark.cs)

```csharp
[BenchmarkRegistration]
internal static void Configure(BenchmarkSuite suite) =>
    suite.Case("chunks.generate/v1", parameters: CaseParameters.Of(("cells", Cells), ("seed", Seed)), unit: "chunk")
        .SetupEachBatch(() => new byte[Cells])
        .Measure(Generate)
        .Expect(1935803248u);
```

A synchronous batch measures the work performed before its callback returns. Both `[Benchmark]` and fluent registrations diagnose an implicitly discarded awaitable, coroutine or job handle in the callback body. To measure only the cost of submitting work, write an explicit discard such as `_ = SubmitAsync();`. Arrange completion and cleanup outside the timed region if subsequent invocations need isolation.

Every kind of case follows the same rules:

- A case is registered as soon as it is defined: by `Measure` for a batch case, by `Frames` or `Operation`, or by `Baseline` or `Add` in a group. There is no closing call. A `Case` without `Measure`, or an `Operation` without a measured operation, fails the catalog with a message saying which call is missing.
- `Setup` runs once per launch, like BenchmarkDotNet's `[GlobalSetup]`. A batch fixture rebuilt before every batch uses `SetupEachBatch`. Both callbacks must return a ready fixture synchronously.
- `Validate` and `Expect` are optional. They check the result after the work and fail the launch with the observed value.
- Batch work takes `operationsPerInvoke`, then `unit`. In a group the argument after the work is always a predicate, so name the others: `.Add("Linq", work, operationsPerInvoke: 1000)`. A positional count does not compile.

`CaseParameters.Of` formats typed values as `cells=256,seed=17` with the invariant culture, so the recorded parameters come from the same constants the workload uses. Each formatted value must be nonempty. A plain string also works if it has the same `name=value,...` form. Registration rejects anything else, such as `"1000"`, which is usually a count meant for `operationsPerInvoke`. For a workload without a fixture, pass a parameterless method directly to `Measure`. For example, if `ComputeChecksum()` returns a `uint`, register it with `suite.Case("checksum/v1").Measure(ComputeChecksum).Expect(1935803248u)`. Use `Expect(value)` for default typed equality or `Validate(predicate)` for a custom check such as a floating-point tolerance. Both check the final result after each workload batch. A predicate can also throw to explain the failure. Work without a result can be a synchronous `Action`. Registration rejects `async void` callbacks. Use `Operation` with a callback that returns an awaitable for asynchronous work. Registration rejects a `Task`, `Awaitable`, coroutine, `AsyncOperation`, async stream or deferred `IEnumerable` result, because the batch would time only starting it: return `.Count()`, `.Sum()` or `.ToArray()`, or use `Operation` for asynchronous work. A synchronous batch that directly calls an async void method or implicitly discards an awaitable produces UB0006. The generator rejects conditional benchmark and registration methods. It also checks for in-scope extension `GetAwaiter` methods on batch results passed to `Measure`, `Baseline` or `Add`.

`SetupEachBatch` creates one fixture per batch. Use a reference type for mutable state shared by invocations. Value-type fixtures pass by value. Chain `.Teardown(...)` after it for resources that need disposal. The timed loop calls the typed workload and consumes each returned value. After timing, the runner validates the final value. Scalar results are recorded after each workload batch. Set `operationsPerInvoke` when one call completes several units of work. The empty-harness diagnostic uses the same delegate dispatch and consumer. Its cost stays in the reported measurement. Reports flag a launch when the empty harness exceeds 20% of the measurement, which means the workload is too small to time apart from its call overhead. With a fresh fixture per batch, or none, they also flag a launch whose final result differs between batches. That usually means the workload changes state that later calls read, so the work per call depends on the calibrated batch size. Use `Setup` with `.ResetEachBatch(...)` when the state should carry within a launch.

Use `Setup` for a fixture that is expensive to construct. It runs before the first pilot batch of each fresh player process. `.ResetEachBatch(...)` runs before every batch, including the three empty harness batches. `.Teardown(...)` runs once after the final batch or when reset, measurement, or validation throws. `CleanupEachBatch` runs after each batch, including a batch whose workload or validation throws. Register synchronous callbacks for fixture hooks and `Configure`.

```csharp
suite.Case("buffer.checksum/v1")
    .Setup(CreateBuffer)
    .ResetEachBatch(buffer => buffer.RestoreInput())
    .Teardown(buffer => buffer.Dispose())
    .Measure(buffer => buffer.ComputeChecksum())
    .Validate(checksum => checksum == ExpectedChecksum);
```

Calibration and warmup charge only the ticks in the timed workload loop. Setup, reset, validation and teardown still count toward the player’s `--timeout-seconds`. Calibration changes how many calls share a batch, so choose inputs whose cost per call stays representative across batch sizes. For workloads that intentionally accumulate state, document the starting state and the sequence being measured. The saved fixture mode must match for a batch comparison.

### Compare implementations

Import **Compare Implementations** from the package's Samples tab. The sample registers three implementations for each of two array lengths and counts elements with `operationsPerInvoke`. Its six case IDs include `Sum.Linq(Length=1000)`. Each group labels the seeded input and checks the expected sum, so you can also [compare two cases in one build](comparisons.md#compare-a-baseline-and-candidate). [Complete sample](../Packages/com.akeit0.unibench/Samples~/CompareImplementations/SumBenchmarks.cs)

```sh
unibench run --project path/to/UnityProject --filter "Sum.*"          # Mono player for this machine
unibench run --project path/to/UnityProject --backend il2cpp --filter "Sum.*" --short
```

`--project` builds with the Library cache, then runs the new player. `--player` takes a built player or the `build.json` that `unibench build` prints. `--short` runs one launch of five batches after a short warmup, to check code while you work. Use the auto interval to judge the precision of timings you keep.

A suite run ends with a Markdown table like BenchmarkDotNet's. Rows of a group sit together, parameters in numeric order and the baseline first. Ratio divides each median by its group's baseline median for the same parameters, unit, operations per invocation, fixture mode, input, validation rule, measurement profile, player build, profiler state and job worker count in the same environment. If several baseline runs match, the report flags the ambiguity and omits those ratios. Allocated is the managed memory allocated per unit, like BenchmarkDotNet's memory diagnoser. A CoreCLR player counts the measuring thread itself. Mono and IL2CPP release players cannot count allocations, so add `--allocations`:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --allocations --filter "Sum.*"
```

It also builds an allocation player: a development player, for the profiler's `GC Allocated In Frame` counter, whose workload scripts are compiled with the timed player's script options and managed code variant. UniBench swaps those assemblies in before packaging and IL2CPP. Times still come from the release player. The allocation player runs one short launch per batch case, and the count covers every thread, so the smallest batch is reported. With prebuilt players, make one with `unibench build ... --allocations` and pass it as `--allocation-player`. When both players report source provenance, their benchmark commit, worktree state, change hash and local package sources must match. Frame and operation cases show gen0 collections as flags instead. The table shows group ratios for matching units, inputs and validation rules, and flags a case whose final result differs from the baseline's.

To measure the change in memory held during each batch, add `--tracked-memory`. For example:

```sh
unibench run --project path/to/UnityProject --backend il2cpp --tracked-memory --filter "Sum.*"
```

This builds the allocation player automatically. With prebuilt Mono or IL2CPP players, pass both `--allocation-player PLAYER` and `--tracked-memory`. The **Unity tracked memory delta** column shows the median signed change in Unity's process-wide `Total Used Memory`, in bytes per measured allocation-player batch. The reads bracket the workload after setup and before validation and teardown. A release of previously held memory can produce a negative delta. Allocating and freeing within the loop can produce zero. Other threads can contribute to the change. The allocation launch in `run.json` stores every delta in batch order alongside the invocation count.

For inputs, use a loop in the registration method. Create each fixture in `Setup` so every case starts with fresh state. The optional validation callback checks the final result of each batch outside the timed loop.

```csharp
suite.Group("Sum", CaseParameters.Of(("Length", 1000)), unit: "element")
    .Setup(() => CreateValues(1000))
    .Baseline("ForLoop", ForLoop, Expect.Equal(12345L), operationsPerInvoke: 1000)
    .Add("Linq", values => values.Sum(v => (long)v), Expect.Equal(12345L), operationsPerInvoke: 1000)
    .Add("Clear", values => Array.Clear(values, 0, values.Length), operationsPerInvoke: 1000); // no result
```

### Recording the workload and its expected result

Pass `inputId: "dataset/v3"` to `Case`, `Group`, `Frames` or `Operation` to record which input the player used. For a byte corpus, compute a digest of the bytes the benchmark consumes during registration:

```csharp
byte[] bytes = LoadCorpus();
using var sha = System.Security.Cryptography.SHA256.Create();
string digest = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
suite.Case("decode/record-count", inputId: "sha256:" + digest)
    .Measure(() => CountRecords(bytes)).Expect(4096);
```

`Expect(value)` and `Expect.Equal(value)` record the type and expected value for primitive values, enums, strings and decimals. For a tolerance, a custom result type or variable valid outputs, give the predicate an ID, for example `.Validate("score/abs-error-0.01-v1", score => Math.Abs(score - 1.0) <= 0.01)`. Groups accept `Expect.Rule<T>(id, predicate)`. Frame and operation cases accept `.Validate(id, () => ...)`. Change the ID when the rule changes.

The player records these declarations as `inputId` and `validationRule` in the case data. `compare` reports a different or one-sided declaration as `incompatible`. The grouped Markdown report matches a baseline by input and rule as well as parameters and environment.

The ratios in a suite table are descriptive: each case's launches run separately, one case after another. To gate a change with a confidence interval, build the two variants into separate players and use `compare`, which runs them in randomized pairs.

Two cautions apply to small loops built with IL2CPP. The native linker can fold methods that compile to identical machine code into one function, so two implementations in a group may run the same code. In a measured IL2CPP player on Windows, a `for` loop and a `foreach` loop over an array, each in a static helper, compiled to identical code and shared one address, as did the benchmark methods that called them. A ratio near 1.00 can mean the implementations are the same after compilation, not that they perform alike. IL2CPP players record the native function each batch case runs, and a suite table flags cases of a group that share one, for example `[same native code as Sum.Foreach(Length=1000)]`. Mono and CoreCLR compile on demand and record `unavailable`. Code placement also changes with every build. In the same experiment, identical machine code for a tight loop ran 5% slower in one player than in another because the loop crossed a 64-byte boundary, and up to 20% slower depending on how it was called. A difference of a few percent between separately built players can come from layout alone, and randomized pairs do not remove it, because a build's layout is fixed for all of its launches.

With a desktop build manifest, UniBench checks its GUID against the player’s `boot.config` before reading generated C++ or symbols. You can also inspect a player directly by passing its path.

To see what a method compiled to, pass an IL2CPP build to `codegen` with the method's C# type and name. IL2CPP drops the namespace. A build manifest links each generated C++ filename to its SHA-256 digest. For older manifests without these hashes, rebuild the player or pass the player path directly to inspect its local files.

```sh
unibench codegen artifacts/build-win-x64-il2cpp-<id>/build.json SumCode.ForLoop
unibench codegen artifacts/build-win-x64-il2cpp-<id>/build.json "Sum.*" --asm
unibench codegen artifacts/build-macos-arm64-il2cpp-<id>/build.json "SumCode.For*" --asm
```

It prints the C++ that IL2CPP generated, which Unity keeps next to the player in the folder ending in `_BackUpThisFolder_ButDontShipItWithYourGame`. For a Windows player it adds the machine code, read with the MSVC `dumpbin` that the build used and the PDB in the same folder. On Windows it also names the function a folded method shares. On macOS it uses Xcode’s `dwarfdump` and `llvm-objdump` via `xcrun` to read ARM64 instructions from the app’s `GameAssembly.dylib`. Keep the matching `GameAssembly.dSYM` in the backup folder. The UUID identifies the build, and the debug symbols give the address range for each method. Both disassemblers show the span of backward branches within a function relative to 64-byte boundaries, such as `head 48 bytes into a 64-byte block, crossing a 64-byte boundary`. `*` matches any characters in a name, and `--cpp` or `--asm` prints only one of the two. Use `codegen` when two implementations measure alike, or when a ratio changes between two builds of the same code.

### Inspect a Burst method

With the UniBench package installed, close the project in other Editors and run `codegen --burst` on its directory. The first command lists the project's Burst Inspector targets. Pass the method the benchmark calls, using the listed signature for an overload. If the method belongs to a benchmark-only assembly, enable `UNIBENCH` in the active Editor profile first. The whole Editor process has a 1,800-second timeout. Set `--timeout-seconds N` to change it or press Ctrl+C to cancel.

```sh
unibench codegen --burst MyProject
unibench codegen --burst MyProject BurstSum.Sum --cpu ARMV8A_AARCH64 > sum.s
unibench codegen --burst MyProject BurstSum.Sum --format diagnostics > sum-diagnostics.txt
```

The default format is `asm`. Choose `il` for .NET IL, `ir` or `ir-opt` for LLVM IR before or after optimization, or `diagnostics` for LLVM optimization remarks. A successful diagnostics export can be empty. The CLI writes Inspector text to stdout and the Editor version, CPU and format to stderr. The default CPU is `ARMV8A_AARCH64` on arm64 and `X64_SSE2` on x64.

This mode uses the built-in Inspector API verified with Unity 6000.6.11f1. It opens the project's pinned Editor and compiles the current source with the entry point's Inspector options, including its safety settings. To establish which instructions shipped in a particular player, inspect that build's binary.

### Run cases in the Editor

While you change code, batch cases can run in the Editor, without a build. Two ways use the project itself, with no copy, so a large project costs only an Editor start:

- **Window > UniBench > Editor Bench** in an open Editor lists the batch cases and shows each selected case’s median time per unit and warmup status. **Copy Markdown** copies the measured rows and their recorded scripting mode. The CLI report includes group ratios and allocation data.
- `unibench run --project PROJECT --in-editor --filter "Sum.*" --short` starts the project's Editor in batch mode, runs the cases and writes the usual run files and table. `list --project PROJECT --in-editor` lists them. The project must be closed in other Editors. `--timeout-seconds` bounds the whole Editor process and defaults to 30 minutes, because the Editor may import and compile first.

Both need the Editor to compile with `UNIBENCH`. Create a Build Profile for benchmarking, add `UNIBENCH` to its Scripting Defines and make it active while you benchmark. Builds from your other profiles stay free of benchmarks. Without it, the menu item explains this, and the CLI reports it from the Editor log.

The Editor measures with the player's own code: calibration, warmup, the empty harness and the measured batches. Each case runs once, one after another, in one process, on the Editor's scripting runtime and with its Code Optimization mode, recorded as release or debug scripts. Debug mode can make code several times slower, and the window offers to switch to Release. Allocated counts every Editor thread. Frame and operation cases run in players only, because the Editor's player loop is not the game's: a filter skips them, and naming one is an error. Reports mark Editor rows `[Unity Editor]` with `Player: editor`, and `compare` treats an Editor run and a player run as incompatible. Use the Editor to check whether a change helps, then confirm it in a release player.

### Benchmark ECS systems

With `com.unity.entities` installed, the package compiles `UniBench.Entities`. Entities 1.x from the registry and the version built into Unity 6.6 and later both work. `BenchmarkWorld` is a private world that updates only the systems you list, using a fixed time step. Each `Tick` runs one `World.Update` and completes every job it scheduled, so the measurement includes the work and not only its scheduling. Mark the systems `[DisableAutoCreation]` so the default world does not also run them. List any system they depend on, such as an entity command buffer system. Import the **Entities Crowd** sample for a Burst-compiled `IJobEntity` over 10,000 entities.

```csharp
BenchmarkWorld crowd = null;
suite.Case("entities.crowd.move/v1", parameters: "entities=10000,dt=0.25", unit: "tick")
    .Setup(() => crowd = Create())
    .Teardown(world => world.Dispose())
    .Measure(world => world.Tick().Ticks)
    .Validate(ticks => Moved(crowd, ticks));
```

The sample creates its world and 10,000 entities once per launch. Each invocation advances the same crowd by one fixed step. Each batch records the cumulative tick count, and validation checks the positions against that count outside the timed loop.

Every player reports whether Burst is `enabled`, `disabled` or `absent`. The report shows it next to the backend. A comparison refuses to mix Burst states unless you declare `--allow-change burst`, which is how to measure a Burst on/off experiment.

Unity 6.6 and later record the target’s effective Managed Code Variant (`Release`, `Instrumented`, `Checked` or `Debug`) at build time. Script Debugging selects `Debug`. The CLI honors the project setting. Reports show C# optimizations separately because Release, Instrumented and Checked can all have optimizations on. To compare variants deliberately, use `--allow-change managedCodeVariant`. An applicable but unrecorded variant prevents comparison and allocation-player matching. Earlier Unity players and the Editor report `not-applicable`.

Opted-in players carry their IL2CPP compiler configuration, IL2CPP code generation mode, managed stripping level and incremental GC setting in their player data. These settings travel with a copied player and appear in `build.json`, startup runs and steady-state runs. `report --format md` displays the settings together. An inapplicable setting reads `not-applicable`. When Burst is active, the player reports its safety checks as `enabled` or `disabled`, or `unknown` if the probe cannot determine their state. A player that cannot find its build stamp reports `unrecorded`.

### Trace a measurement to its sources

A new `run.json` records the collecting CLI in `collector`, including its version, Git commit, worktree state at compilation, and .NET assembly module ID. A build records the same fields for its CLI in `build.json` under `builder`. Compiling a dirty checkout records the parent commit and `dirty`. The module ID identifies the compiled module even when two builds have the same parent commit.

The CLI snapshots the original Unity project before staging it. The player carries the benchmark commit and worktree state plus the builder identity in StreamingAssets. Startup and steady-state launches return this provenance beside Unity's build GUID, including when the executable is copied or the app is run on iOS. Match that GUID to `build.json`, and match the builder module ID to identify the build tool. A subsequent collector can have a different commit and module ID. Direct Unity builds record the project state and leave the CLI builder fields empty. CLI Editor runs record the project state when launching the Editor.

Git state covers staged, unstaged and non-ignored untracked changes across the containing repository. Ignored files fall outside that scope. A missing commit is empty and an unavailable status is `unknown`. A dirty stamp identifies the parent revision and the build, and `benchmarkChanges` hashes the edits: tracked changes against HEAD plus the paths and contents of untracked files. The fingerprint also covers dirty initialized submodules recursively, including their untracked files. Save submodule edits separately to reproduce them from the parent patch. An empty hash means the changes could not be fingerprinted. A CLI build of a dirty project writes `source-changes.patch` (tracked changes) and `source-changes.json` (commit, hash and untracked file list) beside `build.json`, and names the JSON in `sourceChanges`. Reapply the patch to the commit to recover tracked edits. Copy untracked files yourself if you need them. Local `file:` packages outside the benchmark repository record their own Git state in `packageSources`, for example `com.example.lib=<commit> (dirty, sha256:…)`. Local package archives are identified by a SHA-256 of the archive bytes. The build requires the packaged stamp. Player verification compares its full contents with the reported provenance. A separate allocation player and an independent rebuild must match a verifiable source identity. Every CLI build records a SHA-256 digest of the staged inputs in `stagedInputs`, including ignored files copied into the build. Allocation and rebuild comparisons require matching digests. Exported plans carry the player provenance when available and use a clean benchmark commit as the default revision label.

### Measure frames

Some costs exist only inside Unity's frame loop, such as `MonoBehaviour.Update` across many objects, physics, animation, the default ECS world or a whole scene. Register those with `Frames`. The player runs real frames and timestamps every top-level phase of the player loop, so each frame records its total and a per-phase breakdown. This works in release players without the profiler. The scope picks what reports and comparisons gate on: `FrameScope.Frame` for the whole frame, or one phase such as `Update` or `FixedUpdate`. [Complete sample](../Packages/com.akeit0.unibench/Samples~/MonoBehaviourCrowd/CrowdFrames.cs)

```csharp
suite.Frames("monobehaviour.crowd.update/v1", parameters: "objects=5000", scope: FrameScope.Update,
    inputId: "Crowd/v1")
    .Scene("Crowd")              // optional: load a scene from the build's scene list first
    .SetupCoroutine(Spawn)       // Spawn yields a frame for the new objects to start
    .Validate(AllUpdatedTogether);
```

When the scene is part of the input, include its revision or content digest in `inputId`. The runner uses `Scene` to load it. Comparison does not check scene names, build indices or scene contents automatically.

Frame and operation cases use `Setup` for a synchronous action and `SetupAsync` for an asynchronous hook. Operation cleanup uses `After` and `AfterAsync` in the same way. Pass a method returning `Task` directly, or use an async lambda for any C# awaitable, including `ValueTask`, Unity’s `Awaitable`, and custom awaitables (for example, `.SetupAsync(async () => await LoadInputsAsync())`). The player waits for completion before continuing. A fault or cancellation fails the launch. Diagnostic UB0014 flags inline synchronous hooks that discard an awaitable call. Use `SetupCoroutine`, `AfterCoroutine` or `RunCoroutine` to poll waits at frame boundaries. They support `yield return null`, nested enumerators (including `WaitForSecondsRealtime` and `WaitUntil`), and `AsyncOperation`. Engine-scheduled instructions such as `WaitForSeconds` are rejected.

By default, each captured frame advances one fixed timestep and runs one fixed update. `SimulatedDeltaTime(seconds)` sets the captured frame duration to a finite, positive number of seconds. With an explicit duration, Unity uses the project's fixed timestep for physics. A captured frame can then contain zero, one or several fixed updates. Vsync and the target frame rate are turned off, and time spent between frames is excluded. Setup runs after the scene loads, warmup frames follow, and then the measured frames. The defaults are 120 warmup and 600 measured frames per launch. Change them with `--warmup-frames` and `--frames`.

A frame sample is main-thread time from the start of the first phase to the end of the last. With graphics, `PostLateUpdate` includes rendering submission and any wait for the GPU or render thread. Run with `--headless` to keep rendering out of the measurement. The report gives each launch's median, 95th percentile and maximum for the scope, plus the median of every phase. It flags frames over twice the median, frames with gen0 collections, and any variation in fixed steps per frame. It also prints the median time between frames, which the frame total excludes, and flags a launch when that time exceeds a quarter of the median frame. A frame or operation case fails if Unity logs an exception while it runs, including during final validation or cleanup. Each launch's median feeds `compare` as for batch cases.

### Measure operations across frames

Scene loads, asynchronous instantiation, asset loads and async methods finish frames after they start. Register them with `Operation`. Each launch runs the operation several times in sequence, 10 by default (change with `--operations`). A sample is the time from the call until the operation completes. Use `RunAsyncOperation` for an `AsyncOperation`, `RunAwaitable` for a Unity `Awaitable`, `RunAsync` for a `Task` or async lambda, and `RunCoroutine` for an `IEnumerator`, which also covers handles that implement `IEnumerator`. The first three are timestamped by their completion callback. A coroutine is observed at the end of each frame, which limits it to frame resolution. The run records which applies. [Complete sample](../Packages/com.akeit0.unibench/Samples~/AsyncInstantiate/InstantiateOperations.cs)

```csharp
suite.Operation("level.load/v1", scope: OperationScope.Warm)
    .RunAsyncOperation(() => SceneManager.LoadSceneAsync("Level", LoadSceneMode.Additive))
    .AfterAsync(async () => await SceneManager.UnloadSceneAsync("Level"))
    .Validate(() => SceneManager.GetSceneByName("Level").isLoaded);
```

The first operation in a launch runs cold within the process, while later ones can reuse loaded assets and warmed code. Reports show the first operation separately from the warm median, plus the frames each operation spanned. `OperationScope.Warm` gates comparisons on the median of the rest of the launch and needs at least two operations. `OperationScope.First` gates on the first operation, which is what a player feels on a first load. Use more launches for `First`, because each launch contributes one cold sample. Vsync and the target frame rate are turned off. `Application.backgroundLoadingPriority` affects asynchronous loading speed, so it is recorded and must match in a comparison. Set it in `Setup` to test another priority. The runner samples it after setup and checks it at the start and completion of each measured operation.

## Run a startup benchmark

1. In your Unity project, add the package from its git URL, as described in [Install the Unity package](#install-the-unity-package).
2. Use `unibench build` with the intended scenes, backend and release settings. For a manual benchmark build, enable `UNIBENCH` in its dedicated Build Profile.
3. From the UniBench repository, run the CLI using the .NET 10 SDK. Replace the player path with your own.

```sh
dotnet restore src/UniBench.Cli --locked-mode
dotnet run -c Release --project src/UniBench.Cli -- startup "build/My Game.exe" --launches 10
```

On macOS, pass the `.app` bundle or its inner executable. Add `--headless` for a separate `-batchmode -nographics` experiment. `--timeout-seconds` sets the per-launch deadline in seconds. The CLI prints the path to `run.json` and stores a Unity log for each process in the same directory. Replay a run on a machine with .NET using its actual path.

```sh
dotnet run -c Release --project src/UniBench.Cli -- report "artifacts/startup-<id>/run.json"
```

Each `run.json` and `build.json` records the CLI version in its `tool` field, including the source commit when built from a git checkout.

A steady-state run (`type` `steady-state-run`, schema 14) records the measured quantity in `metric`. Batches use `steady-state-batch-ns-per-operation`, frames use `player-loop-ns-per-frame`, and async operations use `async-ns-per-operation`. The case records the logical batch unit, measured frame phase, or First/Warm operation scope. A run manifest uses `steady-state-pending` until the first successful measurement. Startup runs (`startup-run`) use the launch-to-receipt metric. Measurement fields are required, so a missing tick count fails replay. See [Names and formats](compatibility.md#names-and-formats).

### What a sample means

The host reads its monotonic clock immediately before starting the player and again when it observes the probe's loopback marker from Unity's `AfterSceneLoad` callback. Launch, engine initialization, marker delivery and host scheduling all contribute to that interval. A playable menu or a presented frame requires a separate endpoint.

Each trial gets a fresh process. OS file caches, shaders and persisted game data can carry over. Results preserve the first launch and trial order so you can inspect a slow first observation. A timeout, early exit or invalid handshake leaves a partial run and produces a failing exit code. [Measurement protocol](design.md#cold-starts)
