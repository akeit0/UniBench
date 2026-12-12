# Compatibility and verification

## Names and formats

These contracts describe 0.2.0. Pre-1.0 releases may change the runtime API, CLI and archive formats. Keep the collecting CLI with archived evidence.

- **Case IDs.** Group registrations use `Group.Method(parameters)`. A basic `[Benchmark]` generates a standalone case named `Assembly::Namespace.Type.Method` for an accessible parameterless instance method with a parameterless constructor. Use explicit registration for variants, groups, fixtures and validation. `CaseParameters.Of` distinguishes `n=1` (Int32) from `n=System.String:1`. Other scalars include their type, floating-point inputs use their exact IEEE bits, including signed zeros and NaN payloads. Decimal inputs retain all four words from decimal.GetBits, including sign and scale. Array digests preserve the same distinctions for elements. Scalar result equality still treats both zeros as equal and all NaNs of the same type as equal. Raw parameter strings are labels supplied by the author.
- **Files.** Top-level CLI documents identify their format with `type` and `schema`: `startup-run`, `steady-state-run`, `benchmark-suite`, `player-build`, `source-changes`, `experiment-plan`, `pilot-report`, `auto-run-report`, `comparison` and `suite-comparison`, all at schema 14. Keep `run.json` together with its sibling `run.json.trials/` directory. Each numbered trial is published once by rename. Trials reference player and case definitions by SHA-256. A suite needs every case directory. Move the complete run or suite directory when archiving or sharing results. Readers reject unknown fields and require JSON numbers for numeric measurements. Each startup or steady-state launch token must be unique within a run and across paired arms. A completed steady-state launch contains only its batch, frame or operation measurements. Each workload batch records its final scalar in `lastResult` with its comparison type in `resultType`. Replay checks both against a declared scalar equality rule for calibration, warmup and measured batches. Custom predicates run in the benchmark process. A grouped case that compares return values records the digest of a supported array once per launch, after the final measured batch. Other array batches leave both fields empty. Void and custom results have an empty comparison type. Completed runs record profiler state and job worker count at measurement boundaries, after setup. A change observed within a measurement fails the launch. Editor runs record the active build target for Unity exports. Frame runs record the effective capture duration after setup and warmup.
- **Exit codes and option names**, as listed in `unibench --help` and in the [comparison guide](comparisons.md).
- **The player protocol.** A player and the CLI that launches it must use the same steady-state protocol, currently 12, so build players with the package version that matches the CLI. The startup handshake uses protocol 2. Replay checks the archive schema and the protocol and launch token format of each embedded measurement. Readers reject duplicate JSON properties.

## Verified configurations

On 2026-12-11, all eight native Windows configurations below passed `validation/smoke.py --release` with steady-state protocol 11 and archive schema 13. Each run built a fresh player, checked startup, batch, frame and async operation cases, exercised failure fixtures and generated benchmark groups, replayed a live paired comparison, and verified Editor export. Mono and IL2CPP also built an allocation player and checked allocation counts and Unity tracked memory deltas. CoreCLR counted allocations in the release player.

| Platform | Unity version | Player backend | Verification |
| --- | --- | --- | --- |
| iOS arm64 | 6000.6.11f1 | IL2CPP | Protocol 11, schema 13 on a physical iPhone 14 (Release). `validation/ios.py` passed catalog discovery, batch, frame and asynchronous operation cases, a failing validator, paired A/A collection and offline replay. |
| Windows x64 | 6000.3.28f1 | Mono, IL2CPP | Both passed `--release` without Entities or Burst on protocol 11. Mono also passed `--release` on protocol 12 / schema 14 with managed code variant `not-applicable`. |
| Windows x64 | 6000.6.11f1 | Mono, IL2CPP | Each backend passed `--release` with and without built-in Entities 6.6.0 (`--entities`). All four configurations reported Burst enabled. The Entities runs verified cumulative ticks and movement of 10,000 entities with Burst 2.0.0. On protocol 12 / schema 14, IL2CPP with Entities passed `--release`, and the Mono variant check passed for Release and Checked. |
| Windows x64 | 7000.0.0a23 | CoreCLR | Passed `--release` with and without built-in Entities 7.0.0. Both players reported integrated Burst enabled. The Entities run also verified ticks and movement. On protocol 12 / schema 14 the native smoke test passed without Entities. Use `--stripping minimal` or higher with this editor. |
| macOS arm64 | 6000.3.28f1 | Mono | Earlier protocol only. A Pipeline cross-build passed native startup, steady-state and offline replay on Apple silicon. Current release smoke is pending. |
| macOS arm64 | 6000.6.11f1 | Mono, IL2CPP | Both backends passed `validation/smoke.py --release` with protocol 11 and schema 13, including release and allocation players, live paired suites, offline replay and Editor export. An earlier run also covered built-in Entities 6.6.0 with Burst 2.0.0. |
| Windows x64 | 6000.6.11f1 | Mono | Earlier protocol only. Cross-built on macOS with status `built`. The build report and x64 executable were checked. The player was not launched. |
| macOS arm64 | CoreCLR-capable editor | CoreCLR | Native build and execution pending. |

## Run the checks

During development, run checks in three tiers. The fixture scripts below take seconds and need no Unity: run them after every change. When a change touches the UPM package, the build or the player protocol, also run `validation/smoke.py` for one affected lane. A lane takes about three minutes, most of it starting around a hundred player processes. Each lane keeps its project at a stable path under `artifacts/smoke-work`, so later runs reuse one Library cache entry instead of adding a new one. Before a release, verify every row and update the table. Use `--release` for native desktop smoke runs. It builds the first player without the cache from a fresh project path and adds a live paired suite comparison on real players. For iOS, run `validation/ios.py` on the device. For a cross-build, check the build report and target architecture.

Reproduce the integration check with Python 3, the .NET 10 SDK, the Unity CLI and a licensed Unity editor with the selected desktop build module and toolchain. The script exercises `doctor` and `build`, checks source-project and local-package hashes, measures startup, lists the catalog and runs the steady-state sample. It verifies the backend, checksum, offline median, fixture resets, slow and allocating workloads, and failure reporting. For Mono and IL2CPP it also builds an allocation player and checks its exact counts. Results go to a unique directory under `artifacts`.

```sh
python validation/smoke.py --editor-version 6000.3.28f1 --backend il2cpp
python validation/smoke.py --editor-version 7000.0.0a23 --backend coreclr
python3 validation/smoke.py --editor-version 6000.3.28f1 --backend mono
python3 validation/smoke.py --editor-version 6000.6.11f1 --backend il2cpp --entities
```

`--entities` adds the editor's built-in Entities package and the Entities Crowd sample. On an editor without a built-in Entities package, pass a registry version, such as `--entities 1.4.2`.

To exercise the iOS transport, export `validation/SmokeProject` with `--target ios-arm64 --backend il2cpp`, sign and install the Release app, then run `python3 validation/ios.py --device DEVICE --bundle BUNDLE_ID`. It checks discovery, batch, frame and operation results, failure evidence, and paired comparison replay.

Run `python validation/opt_in.py --editor-version 6000.6.11f1 --entities 6.6.0` to build a normal Mono player and a benchmark Mono player from the same project through Unity Pipeline. The check inspects both players' assemblies, launches the normal game with both benchmark request variables set, then checks startup, catalog discovery and a measured case in the benchmark player.

Run `python validation/managed_variant.py --editor-version 6000.6.11f1` to build Release and Checked Mono players, verify the conditional workload and allocation counts, and replay the comparison with and without an explicit variant change.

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
