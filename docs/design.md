# UniBench design

The executable slice covers project diagnostics, Pipeline player builds, desktop process startup through the first scene, steady-state workloads, ECS systems, player-loop frames, operations that span frames, randomized paired comparisons, catalog discovery and offline reporting. Additional startup milestones and device runners below are proposed contracts.

## Questions and measurement boundaries

| Developer question | Metric and unit | Experimental unit |
| --- | --- | --- |
| How long does my built app take to reach its first scene? | Host-observed launch to receipt of the player's `AfterSceneLoad` signal, ms | One fresh OS process |
| When can a player interact with my game? | Launch to a named application marker such as `menu.accepts-input`, ms | One fresh OS process, marker semantics supplied by the app |
| What does the first call to my serializer cost? | Player-local duration of one invocation, ns or µs | One invocation per fresh process with no pilot calls |
| What is the recurring cost of generating one chunk? | Elapsed batch ticks divided by completed chunks, ns/op | Batches nested inside a player launch |

An Editor domain reload, a process launch, first scene initialization, first presented frame, and end of shader compilation describe different intervals. Give each interval a durable metric ID. A GPU or frame benchmark requires its own completion signal. Timing the submission of a job answers a CPU submission question. A benchmark for completed work must join the job within its measured region.

## Package and process boundaries

| Component | Owns | Dependency boundary |
| --- | --- | --- |
| UPM runtime | Main-thread lifecycle callbacks, typed case registration, clocks, batch loop, raw samples | Small C# assembly with static references that Unity's linker can follow |
| Editor build integration | Resolve target and installed backend, build instrumented standalone player, emit build manifest | Editor-only assembly, version-specific adapters for build settings |
| `unibench` host | Resolve player, launch, monitor, collect evidence, report and compare | .NET 10 tool, NuGet lock file, no package dependencies |
| Target adapter | Discover capabilities, deploy, launch, receive markers, fetch logs, stop owned process | Desktop local process and loopback first. Device adapters can provide their own transport and clock domain |

Keeping statistics in the host lets the same raw run be reanalyzed after an estimator change. It also keeps their cost outside the timed Unity process. Medians and percentiles use Hyndman–Fan type 7 interpolation, the default of R and NumPy, implemented in `Statistics.cs` without a package dependency. Store the analysis version alongside any future persisted summary.

### Backend and platform policy

The first release target is native Windows x64 and macOS arm64. Maintain a row per Unity **patch**, OS, architecture, backend and build configuration. Candidate lanes are Unity 6000.3 for Mono and IL2CPP, and a separately pinned CoreCLR-capable editor. Unity documents experimental desktop CoreCLR in 6000.7 and CoreCLR in 7000.0. Preview editors get their own results and CI lane. Comparing Mono on 6000.3 with CoreCLR on 7000.0 changes the engine as well as the runtime. Use a common supported editor patch for a backend-only experiment. [Unity 6.7 CoreCLR](https://docs.unity.com/en-us/engine/6000.7/manual/programming-environment/scripting-backends/coreclr) · [Unity 7 scripting backends](https://docs.unity.com/en-us/engine/7000.0/manual/programming-environment/scripting-backends/intro)

The `doctor` command resolves the project's pinned editor and enumerates candidate build targets, architecture, installed player modules and native compiler toolchains. Report `unavailable` with the missing prerequisite, `candidate` for a plausible build, and `verified` only after an actual player reports the requested backend. Use build settings for the requested backend and compile-time player symbols for the observed one. Capture the executing process architecture separately from the host CPU, including translated execution on macOS. Later Linux and device adapters implement the same build/launch/collect contracts and declare their supported metrics. A remote launch command introduces transport latency and gets its own metric definition.

## Cold starts

1. Build once, then run an immutable build for all launches in a series. Start a host loopback listener with a per-launch token. Resolve the executable and log destination before timing. On macOS, read `CFBundleExecutable` and launch the binary directly. This defines command-line launch semantics on both platforms.
2. Read the host monotonic clock immediately before starting the process. The first `AfterSceneLoad` callback sends the token to the host. Stop the interval when the host observes the datagram. This includes OS launch, Unity initialization, probe and IPC overhead, and host scheduling latency. Both timestamps use the same clock. Callback ordering within a Unity lifecycle phase can vary. [Unity initialization phases](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/RuntimeInitializeLoadType.html)
3. After sending the marker, send build GUID, Unity version, compiled backend and build mode. Check the per-launch token, endpoint, protocol version and exit status. Request clean player shutdown after acknowledgement. Use a separate deadline for each launch. Preserve failures and earlier successful observations. A missing packet invalidates the trial.
4. Retain launch order, including the first launch. Default cache policy is **uncontrolled**. Each launch gets a fresh managed heap and runtime initialization. Filesystem pages, shader caches, player preferences, OS services and thermal state can persist. Record external reset procedures as separate experimental conditions if a study requires a first-install or post-reboot measurement.

The prototype's marker is observable in headless and graphical players. Headless is opt-in and recorded. Proposed application markers must declare their name and version and signal once. First-call latency will use one player-local timestamp pair around the declared payload and record any fixture setup separately. Leave the payload untouched until that pair starts, including discovery, calibration and warmup.

## Steady-state protocol

The authoring API uses explicit registration in a benchmark assembly. Subscribe to `BenchmarkSuite.Configure` from a `BeforeSceneLoad` callback. The player builds the catalog when the launcher requests `list` or `run`. Closed generic runners and typed delegates support ahead-of-time compilation.

The runtime, ECS integration and registration assemblies require the `UNIBENCH` scripting define. The Pipeline build command adds it through `BuildPlayerOptions.extraScriptingDefines` for a single player compilation. The `Game.Benchmarks` sample assembly gives project-owned registrations the same constraint. A normal build can therefore keep the package installed while omitting its lifecycle callbacks and workloads.

```csharp
suite.Case("chunks.generate/v1", parameters: "seed=17", unit: "chunk")
    .SetupEachBatch(() => new ChunkGenerator(seed: 17))
    .Measure(generator => generator.GenerateChecksum())
    .Validate(checksum => checksum == ExpectedChecksum);
```

Give each case a stable ID, parameters, unit, operations per invocation, fixture lifetime and state-reset rule. Reject duplicate IDs before measuring. The built catalog holds direct references to closed generic runners. Keep discovery, reflection, dynamic code generation and per-call boxing outside the timed loop. For stateful cases allow explicit batch setup and teardown. A case whose state cannot be reset must declare the sequence of operations it measures.

A parameterless `Measure(Func<TResult>)` runs workloads that need no setup. Its empty harness uses the same parameterless delegate signature. Both forms support `Expect(value)` for typed equality and `Validate(predicate)` for custom validation after a workload batch.

1. **Calibrate.** Use `Stopwatch.GetTimestamp` and save its frequency. Measure a distribution of back-to-back timer reads and an empty harness with matching dispatch. Grow batch size geometrically until duration exceeds both a target of 10 ms and 100 times the observed timer-read floor. Cap the pilot at a declared time and iteration budget. Flag cases too short to resolve. Publish the empty-harness cost as a diagnostic. Automatic subtraction can produce negative samples or hide dispatch costs.
2. **Warm up.** The default minimum is eight batches and 500 ms of timed workload. Compare the median of the last three warmup batches with the preceding three. Continue while the difference exceeds 10%, up to two seconds of timed workload or 1,000 batches. A missed minimum or ongoing drift at the cap earns an `unstable` flag. Both calibration passes also budget the sum of recorded workload ticks. The host enforces a separate wall-clock deadline for the whole process.
3. **Confirm and measure.** Recheck the batch size after warmup because JIT tiering can change throughput. Each calibration pass doubles from its starting count up to 1,048,576 invocations or a two-second budget. The target is the larger of the requested duration and 100 times the median of 101 timer-read deltas, with a floor of one tick for that median. Run three empty-harness batches at the final fixed size. Before each empty-harness and measured batch, after setup and reset, run `GC.Collect`, wait for finalizers and collect again, outside the timer. Every recorded batch then starts from the same heap state. Calibration and warmup batches skip the collection because they can number in the hundreds. The default profile then collects 5 independent launches × 20 measured batches. Keep validation, fixture construction, teardown, result serialization and clock conversion outside the timed loop. Consume every result and validate the final value of each workload batch.
4. **Interpret.** Compute `ns/op = elapsedTicks × 1e9 / frequency / completedOperations` using floating point after the tick difference. Group by case, parameters and launch. Summarize each launch by its median batch, then summarize across launches with equal launch weights. Mark GC counts, Burst state, graphics mode, job worker count and profiler attachment when available. Preserve exceptional values and slow batches. A long frame can be the observation the developer most needs.

Defaults are initial experimental choices. Ratify them on near-empty, allocation-heavy, bursty, and long-running fixtures on each supported backend. Allocation counts, GPU counters and per-thread CPU timers require separate capability checks and measurement passes. Enabling a profiler changes the experiment.

Calibration and warmup budgets count only timed workload ticks, so per-batch setup does not consume them. A separate 15-second wall-clock limit, which includes setup and teardown, keeps expensive fixtures from running into the host's process timeout. A launch that stops on the wall-clock limit before warmup settles is flagged as unstable.

`SetupEachBatch` creates and releases a fixture around each batch. `Setup` encloses the whole launch, from pilot through measurement. Its optional reset runs outside the timer before every batch, including empty harness batches. The batch case records the fixture mode. Comparisons require matching fixture modes.

The desktop steady-state transport uses one request file and one atomically renamed response per launch. The host checks protocol version, launch token, case identity, batch counts, calibration sequence and exit status. Ordered pilot, warmup, post-warmup confirmation, empty-harness and measured batches stay in the run. Reports include within-launch batch ranges and the range of launch medians. With six or more measured batches, a change over 10% between the first and last three-batch medians gets a drift flag. These diagnostics do not yield a confidence interval. Generation-zero collection counts, Unity profiler enablement, job-worker count, Burst state and the requested headless flag are available in this version. Reports flag launches whose measured batches collected. Burst state is `enabled` or `disabled` when the player includes Burst and `absent` otherwise. Comparisons treat it as a condition that can be declared as an intended change.

### Frame cases

Batch cases cannot observe costs that Unity incurs only inside its frame loop, such as `MonoBehaviour.Update` across thousands of objects, physics steps, animation, the default ECS world or a loaded scene. A frame case runs real frames instead. At `AfterSceneLoad` the runner wraps every top-level phase of the current player loop with start and end timestamps. Systems that other packages added before that point, such as the default ECS world, stay in their phases. A frame's total runs from the start of the first phase to the end of the last, which excludes time between frames. A phase's duration adds up every run of that phase within the frame, because `FixedUpdate` runs once per fixed step, which can be zero or several times per frame. Unity 6.6 players also have `UpdatePreFrame`, `UpdatePostFrame` and `RuntimeContentSystem` phases, so the runner discovers phases instead of assuming a list. Mono and IL2CPP players report `Stopwatch` at 10 MHz, and each timestamp difference rounds independently. Phase durations can therefore exceed the frame total by up to one 100 ns tick per phase run. The host allows exactly that and rejects anything larger. A phase that takes only a few ticks is at timer resolution.

The runner loads the optional scene, runs setup until its coroutine finishes, runs the warmup frames and records the measured frames. Validation runs after the last measured frame. Vsync and the target frame rate are disabled. `Time.captureDeltaTime` fixes simulated time per frame, by default to `Time.fixedDeltaTime`. Unity rounds the captured step, for example 0.02 to 0.019999992, so the default also sets the fixed step to the captured value. Otherwise some frames would run zero or two fixed updates. The runner records fixed steps per frame, and reports flag any variation. A machine that renders faster therefore does not simulate less per frame, and each frame runs exactly one fixed update. The simulated time step, phase list and gated scope are recorded, and comparisons require them to match.

A frame sequence is autocorrelated, and hitches matter as much as typical frames. Each launch is still summarized by the median of its scope, and launches remain the experimental unit for comparisons. Reports add the 95th percentile, the maximum, the number of frames over twice the median and gen0 collections per frame. Unity's profiler markers would give finer scopes, but only some are available in release players. They need a separate capability check before they can become scopes.

Each measured frame also records the time from the end of the previous frame's last phase to the start of its first phase. The frame total excludes that time, which can hold presentation, waits for the render thread and engine work scheduled outside the player loop. Reports print its median per launch and flag a launch when it exceeds a quarter of the median frame.

Frame and operation cases fail when Unity logs an exception while they run, from setup through the last measured frame or operation. Unity keeps running after an exception in `Update`, a coroutine or a job, so a case could otherwise finish with less work than intended and still pass validation.

### Operation cases

Operations that span frames, such as asynchronous scene loads, `InstantiateAsync`, asset loads and async methods, use a different metric: the time from the call until one operation completes. A hook at the end of the player loop runs setup once, then each operation, its validation and an optional unmeasured `After` step, such as unloading the scene. `AsyncOperation.completed`, `Awaitable` continuations and `Task` continuations stamp completion as it happens. A `Task` continuation can run on a worker thread. A coroutine-style operation advances once when called and then at the end of every frame, so completion is known only to the frame. The run records the completion mode and requires it to stay constant.

Within one launch, the first operation is cold for the process: code paths are first executed and assets first loaded. The runner keeps every operation in order and records the frames each spanned and its gen0 collections. A case gates on either the first operation or the median of the remaining ones. Comparisons treat launches as the unit either way. `Application.backgroundLoadingPriority` changes asynchronous loading throughput, so it is recorded as a condition. File-system caches persist across launches, as for startup, so a first operation in a later launch is not a cold-disk measurement.

### Implementation groups

Comparing several implementations of the same work is the most common microbenchmark question. A group gives batch cases a shared name and one baseline, and every case still runs in its own launches, so one implementation's JIT state, heap or caches never leak into another's. A Roslyn source generator turns `[Benchmark]` classes into group registrations at compile time. Generated code calls the methods directly, so it needs no reflection, survives IL2CPP stripping and reports unsupported shapes as compile errors rather than as runtime failures in a built player. The generator targets netstandard2.0 and Roslyn 4.3, the oldest Unity supports, and Unity applies it only to assemblies that reference the runtime.

Ratios to the baseline are descriptive. Cases in a suite run one after another, so slow drift in the machine affects them unequally. The report compares only rows with the same group, parameters and environment, and flags a case whose final result differs from the baseline's, because implementations that disagree are not comparable. A decision on one change still belongs to `compare`, which pairs launches of two players.

Allocation is counted around the timed loop of each batch, outside the timed interval, so it adds no cost to the measurement. The player probes once for a counter that sees a known 64 KB allocation and reads zero for no work, and records which one it found in `allocationCounter`:

- `thread`: `GC.GetAllocatedBytesForCurrentThread`, exact for the measuring thread. Only CoreCLR implements it. IL2CPP throws and Unity's Mono, built with the Boehm collector, returns no count.
- `frame`: the profiler's `GC Allocated In Frame` counter, exact for every thread during the current frame. A batch runs within one frame, so two reads bracket it. Only development players expose the counter: in a release player it is invalid, and so are `GC Allocation In Frame Count` and the `GC.Alloc` marker. Other threads can only add to it, so reports take the smallest batch.

Heap-size differences are no substitute. `GC Used Memory` and `Profiler.GetMonoUsedSizeLong` fall when a collection runs, and with the collector disabled Boehm still grows in 4 KB pages and refills free slots inside blocks it already counts, so a small allocation reads zero.

A development player is not a release player, so Mono and IL2CPP keep timing in the release player and count in a separate allocation player that `unibench build --allocations` makes. Unity hard-codes debug compilation for development players' scripts (`ScriptAssemblySettings.CodeOptimization`), and debug code can allocate differently, so the build first compiles the scripts as release with `PlayerBuildInterface.CompilePlayerScripts` and swaps them in from `IPostBuildPlayerScriptDLLs`, before Mono packaging or IL2CPP conversion. The player records `scripts` from the `DebuggableAttribute` of its assemblies, and the build fails unless every compiled assembly was replaced. A run stores the allocation launch beside its timed launches and rejects one from a player whose backend, editor, CPU or build settings differ. Unity's Performance Testing package counts `GC.Alloc` calls on the test thread with `Measure.Method().GC()` and times inside development players with debug scripts. UniBench reports bytes, like BenchmarkDotNet, and keeps timing in release players.

## Evidence, uncertainty and comparisons

Startup schema 1 stores the metric, host tick frequency, launch conditions, requested count, ordered trial records, build metadata and error status in `run.json`. A successful launch has positive elapsed ticks, player metadata and a zero exit code. A failed launch can retain the observed ticks for diagnosis. The CLI snapshots the file after each completed trial and reports a median and range only for a complete series. A single launch supports a descriptive observation only.

Steady-state schema 1 assigns separate metric IDs to batches, player-loop frames and async operations. Readers validate the ID against each measured case. The steady-state schema follows the player wire protocol, version 1. Readers accept only the current schemas and require every recorded field, so a file from another version fails instead of reading defaults. Opted-in player builds package compiler, code generation, stripping and incremental GC settings under StreamingAssets. Startup reads the metadata after sending the timed marker. Reports retain these values for offline comparisons.

For the expanded schema, add exact CLI/package/protocol versions, timer resolution, architecture, project revision and dirty state, build options, scene identity, package-lock hash, runtime/GC options, launch arguments, cache policy and relevant hardware/power settings. Use explicit unavailable values for fields the target cannot expose. Compute build fingerprints outside a cold-start session so hashing an entire build cannot warm its files immediately before launch. Keep raw data immutable and derived reports versioned separately. Readers reject unknown major schema versions.

For a regression experiment, build A and B first. Run paired blocks on the same machine and randomize AB versus BA order using a stored seed. Reduce each process to one observation. Compute a log ratio per pair, exponentiate its median, and report a distribution-free interval for the median using binomial order statistics. Fix block count and a practical threshold before collecting data. When the block count cannot support the requested confidence, report insufficient evidence. A regression requires the whole interval above the practical slowdown threshold. Intervals crossing the threshold are inconclusive. When the whole interval lies below the mirrored speedup threshold, 1/(1 + threshold), the verdict is improvement. It gates like no-regression. Multiple named gating metrics require a prespecified family-wise error budget. Independently collected runs can show descriptive differences while lacking a valid pairing.

Compare only compatible units, endpoints and measurement profiles. For intended changes such as a backend switch, require the comparison request to name the changed dimension. Show other differences such as Unity patch, hardware or rendering mode before a verdict. Never pool a batch count as if it were a process count. Publish failure rates alongside timing when comparing completed work.

The implemented collector balances AB and BA counts to within one block, shuffles their order with a recorded seed, and persists both plans before the first launch. Sequence numbers identify the actual execution slot. Replay checks the experiment ID, arm roles, schedule, gate and trial order. A failed launch stops collection and leaves both snapshots available. Comparison checks the recorded metadata. CPU model, host OS and architecture are available there. Power state, unique machine identity and startup scene identity are not recorded.

For sorted paired ratios and one-based rank k, the endpoints are observations k and n−k+1. Choose the largest k for which twice the lower binomial tail through k−1 fits the error budget. The implementation uses integer binomial counts and divides the budget by the declared family size. Coverage assumes independent blocks sampling a common median effect. Discreteness can raise coverage above the requested level, and ties can make the interval conservative. The reported percentage change is 100 × (ratio − 1).

The optional Wilcoxon method replaces the median log ratio with the Hodges–Lehmann estimate, the median of the n(n+1)/2 Walsh averages of log ratios. Its interval runs between Walsh averages k and M−k+1, where k is the largest rank whose lower null tail of the signed-rank statistic fits half the error budget. The tail is exact up to 400 blocks and uses a continuity-corrected normal approximation above that. The method assumes a symmetric distribution of log ratios. It is narrower than the sign interval when that holds, and ties make its coverage approximate. The chosen method is part of the recorded gate, so replay cannot switch it after collection. [Sign-based inference for the median](https://online.stat.psu.edu/stat500/Lesson11)

## CLI and build lifecycle

| Command | Contract | Stage |
| --- | --- | --- |
| `unibench startup PLAYER --launches 10 --out runs` | Build-independent launch-to-first-scene sampling, one directory per run | Implemented |
| `unibench report RUN.json` | Replay the statistical summary without Unity installed | Implemented |
| `unibench report RUN.json ... --md` | Summarize several runs as one BenchmarkDotNet-style Markdown table, with shared settings in an environment block | Implemented |
| `unibench doctor --project Game --target macos-arm64` | Explain usable editor, modules, compiler and architecture | Implemented |
| `unibench build --project Game --target win-x64 --backend il2cpp` | Return an immutable player directory and build manifest | Implemented |
| `unibench list --player PATH` | List stable case IDs and parameters from the built catalog | Implemented |
| `unibench run --player PATH --case chunks.generate/v1` | Calibrate, warm up, measure and persist ordered batches | Implemented |
| `unibench run --player PATH --case monobehaviour.crowd.update/v1` | Load, set up, warm up and record player-loop frames with per-phase times | Implemented |
| `unibench run --player PATH --case objects.instantiate-async/v1` | Time a sequence of cross-frame operations to completion, first and warm separately | Implemented |
| `unibench compare A.json B.json` | Explain compatibility, effect size and paired confidence interval from retained evidence | Implemented |
| `unibench compare --baseline-player A --candidate-player B --case ID --ci` | Collect randomized launch pairs and apply a prespecified regression gate | Implemented |
| `unibench run --player PATH --all` | Select the catalog, save one run per case and write a portable suite index | Implemented |
| `unibench compare --baseline-player A --candidate-player B --filter 'chunks.*' --ci` | Match selected IDs across catalogs and divide the family error budget across their paired comparisons | Implemented |

Human-readable output chooses one display unit per group of related values: the largest of ns, µs, ms and s in which the smallest positive value is at least 1. A median shares a unit with its range and the two arms of a comparison share one, so readers compare digits, not units. Stored evidence and `--json` output keep raw ticks or the recorded unit, so a display change never changes a decision.

The build command resolves the selected editor through the Unity CLI and creates a private project copy. It stages local package inputs, installs Unity Pipeline in the copy and calls the registered editor command with `unity run --command unibench_build`. The command selects the standalone architecture and scripting backend and builds the enabled scenes with release settings. The host checks the CLI exit, Unity build report and binary architecture. A local catalog probe verifies the observed backend, version, build GUID and release mode before publication on a compatible host. Cross-builds retain a distinct `built` status. Human diagnostics go to stderr and the successful manifest path goes to stdout. [Unity Pipeline](https://docs.unity.com/en-us/unity-cli/unity-pipeline/unity-pipeline-package)

Builds retain Unity’s imported `Library` under a key derived from the source project path, selected editor patch, target and backend. Each key has a stable staged project path and an exclusive lock. Every build copies the current inputs into a fresh workspace at that path. After successful build verification, the host moves the Library out of the workspace before cleanup. A subsequent build can reuse the import database while observing source deletions and changes to local packages. `--no-cache` uses a disposable project. The build manifest records which path was taken.

## Delivery criteria

| Milestone | Evidence required |
| --- | --- |
| Desktop startup slice | Package a stripped release player, launch twice, assert its backend, replay its raw file. Exercise exit-before-marker, timeout, incomplete evidence and known median. Repeat natively on Windows x64 and macOS arm64. |
| Steady-state preview | Run one registered case with identical checksum across Mono, IL2CPP and CoreCLR. Fixture tests distinguish timer floor, long work, reset state and allocation spikes. Show all raw batches and within/between-launch spread. |
| Comparable builds | Pin editor patches and toolchains. Verify the build manifest against the running player, abort a failed build without project drift, verify repeat runs preserve output. |
| Regression reporting | Replay synthetic ties, drift, insufficient blocks, incompatible metadata and known shifts. Verify effect direction, coverage and threshold behavior before enabling CI failure. |
| Platform expansion | For each new adapter, document launch and timing boundaries. Run the same failure and correctness fixtures on native hardware and publish a tested capability row. |

Functional smoke tests may run on shared CI machines. Timing claims require separate controlled runs with recorded machine state. The two-launch smoke fixture is deliberately small enough to catch runtime, linker and protocol failures in routine development.
