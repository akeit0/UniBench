# UniBench

UniBench is a command-line benchmark runner for Unity. Build a player once, measure startup or steady-state CPU work, and inspect the generated code. Save the measurements and build settings to compare implementations or replay results without launching Unity.

## Try one comparison with 0.2.0

Use a small project on Windows x64 or macOS arm64 with Unity 6000.3 or later, the native desktop build module, the Unity CLI on your PATH and the .NET 10 SDK.

1. [Install the CLI](docs/build.md#install-the-cli-from-a-release) from the 0.2.0 release asset or [pack it locally](docs/build.md#install-the-cli-from-a-checkout).
2. In Unity Package Manager, [install the matching package](docs/benchmarks.md#install-the-unity-package) and import [**Samples → Compare Implementations**](docs/benchmarks.md#compare-implementations). From a checkout, use **Install package from disk** and select `Packages/com.akeit0.unibench/package.json`.
3. Build once and check the six cases. In PowerShell, replace the project path and run each command after the previous one succeeds. The CLI builds a Mono player for the host platform by default.

   ```powershell
   $player = unibench build --project "path/to/My Game"
   unibench run --player $player --filter "Sum.*" --short --headless
   unibench compare --player $player --baseline-case 'Sum.ForLoop(Length=100000)' --candidate-case 'Sum.Foreach(Length=100000)' --headless --ci --timeline
   ```

The first build imports a private copy of the project. Later builds reuse its Library cache. The short run checks each case once. The comparison launches the same player twice per pair and checks that both loops sum 100,000 integers to `-288708`. Switch to `--backend il2cpp` at build time to test that backend.

Read the interval for **Foreach time / ForLoop time**. In one Windows Mono run, 12 pairs gave **0.9970×** with an interval of **0.9829–1.0258**. That includes equal performance and clears the 5% slowdown limit for this build. A lower bound above 1.05 means regression. An interval spanning the limit leaves the decision open. Check the verdict and reason too. Measurement quality can withhold a decision.

To inspect the same measurements later, keep the entire comparison directory. From that directory run `unibench compare baseline/run.json candidate/run.json --ci --timeline`. Replay needs only the CLI and the saved data.

The [comparison guide](docs/comparisons.md) explains the interval, warnings and CI exit codes. For tiny loops, check for [identical native code](docs/benchmarks.md#compare-implementations) before interpreting a difference.

To benchmark your own code, import **Benchmark Assembly** and [register a case](docs/benchmarks.md#author-a-case). Benchmark hooks compile only when the build defines `UNIBENCH`.

## Choose what to measure

| Question | Command | Result |
| --- | --- | --- |
| How long does desktop startup take? | `startup PLAYER --launches 10` | Time from just before process launch until the CLI receives the first scene’s `AfterSceneLoad` signal. |
| Does my case run and give a plausible time? | `run --short` | One fresh launch. |
| How long does it take across launches of this build? | `run` | A pilot sizes an independent main run. The report gives the median, its 95% interval and whether it met the precision target. |
| Did a change slow it down by more than 5%? | `compare --ci` | Up to 12 launch pairs by default. The report gives the observed candidate/baseline ratio and compares its interval with the threshold. |

To compare two builds of the **Chunk Generation** sample, pass their saved build manifests. Run both players on the same machine:

```sh
unibench compare --baseline-player baseline/build.json --candidate-player candidate/build.json --case chunks.generate/v1 --headless --ci
```

When upgrading from 0.1.0, rebuild your benchmark players with the matching Unity package and keep the old CLI for older archives. [Formats and verified configurations](docs/compatibility.md)

## Guides

- [Build players](docs/build.md) for Windows x64, macOS arm64 or a physical iOS device.
- [Write and run benchmarks](docs/benchmarks.md) for CPU work, allocations, ECS, frames, asynchronous operations and desktop startup.
- [Compare builds and share results](docs/comparisons.md) with pilot sizing, suites, CI and offline reports.
- [Measurement design](docs/design.md) and [verified Unity versions and backends](docs/compatibility.md#verified-configurations).

UniBench's original code and design use the BSD Zero Clause License. The host CLI ships Perfolizer and Pragmastat under their MIT terms. [License](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)
