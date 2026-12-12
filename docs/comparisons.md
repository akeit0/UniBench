# Compare a baseline and candidate

For a CI gate, build both players first and run them on the same machine. This example compares chunk generation over 12 fresh-process pairs with a 5% practical slowdown threshold and 95% requested confidence. Replace the player paths with the `player` values from your build manifests. Use `--startup` in place of `--case ID` for process startup.

```sh
unibench compare --baseline-player "baseline/Game.exe" --candidate-player "candidate/Game.exe" --case chunks.generate/v1 --blocks 12 --threshold-percent 5 --confidence 0.95 --headless --ci --format json
```

The command randomizes which player runs first in each block. It writes the plan before launching either player and records the seed, order, threshold, and outcomes alongside the raw samples. Its evidence directory contains `baseline/run.json`, `candidate/run.json` and `comparison.json`. To replay the decision offline, pass the two run files in baseline–candidate order.

```sh
unibench compare baseline/run.json candidate/run.json --ci
```

To compare two implementations in one steady-state player, bind one player and name both cases. Each block launches the player twice, once per case. AB and BA occur equally often for an even block count. On iOS, pass the installed bundle ID as the player and add `--device DEVICE`.

```sh
unibench compare --player "$player" --baseline-case 'Sum.ForLoop(Length=100000)' \
    --candidate-case 'Sum.Foreach(Length=100000)' --blocks 40 --seed 1415 --timeline
```

Both cases must declare the same nonempty input ID and validation rule. Parameters, unit, operations per invocation, fixture mode, workload kind and scope must also match. The report uses candidate time divided by baseline time. The saved case assignments allow offline replay with the two run files and fresh collection with `compare --plan experiment.json --player "$player"`.

To repeat the collection on a compatible machine or CI worker, export the completed pair as a version-controlled experiment plan. Pass the two suite indexes to export a whole suite. Each arm defaults to its recorded revision label or, for a clean checkout, its own stamped commit. Use explicit revision labels for otherwise unlabeled runs.

```sh
unibench plan baseline/run.json candidate/run.json \
    --baseline-revision "$BASE_COMMIT" --candidate-revision "$HEAD_COMMIT" > experiment.json
unibench compare --plan experiment.json --baseline-player path/to/A/build.json \
    --candidate-player path/to/B/build.json --out reruns --timeline --ci
```

The plan fixes the selected case IDs, workload declarations, build GUIDs and settings for both players, the profile fields used by the selected case kinds, case seeds, exact block order and decision threshold. Supply the original built players at their current locations. For iOS, add `--device DEVICE` and bind each arm to an installed bundle ID. The CLI checks the build GUID, settings and workload reported by each launch and records a mismatch as a failed launch with the expected and observed values.

Each collection gets a new evidence directory and experiment ID. It saves a copy of the plan as `experiment.json`. Exporting the new pair preserves the source labels. You can review changes to versioned plans with an ordinary Git diff. Machine details such as the CPU and OS version remain in each run. A plan fixes the measurement conditions and launch order, while timings can still vary between sessions.

The effect is candidate time divided by baseline time. For example, **1.12× means 12% slower**. Each steady-state process contributes its median batch time per operation. Each startup process contributes one launch time. The host CLI uses Perfolizer for medians and percentiles. The paired estimate exponentiates the median log ratio. UniBench bounds a common candidate/baseline multiplier using the balanced AB/BA assignment distribution. This allows fixed first/second-slot timing differences to vary by pair and assumes one launch does not change the next launch’s potential time. The CI gate compares the bounds with the practical threshold. Reports include both arms' launch failures, quality warnings and differences in recorded settings. [Statistical method](design.md#evidence-uncertainty-and-comparisons)

| CI exit | Meaning |
| --- | --- |
| `0` | The upper confidence bound is at or below the practical threshold. The verdict is `improvement` when the whole interval is faster than the mirrored threshold (below 1/1.05 for 5%), and `no-regression` otherwise. |
| `1` | Input error, incompatible settings, failed launch or incomplete run. |
| `2` | Regression. The lower confidence bound exceeds the threshold. |
| `3` | No decision. The interval crosses the threshold, there are too few blocks, or the evidence is preliminary, unpaired or lacks the required measurement quality. |
| `130` | Interrupted with Ctrl+C. |

Every command uses the same codes. Without `--ci`, a comparison that completes exits `0` whatever its verdict, and only errors exit `1`. A pilot exits `3` when it cannot issue a main plan. Codes 4 to 63 are reserved for later outcomes, so treat any other nonzero code as a failure.

For paired runs, `compare` also shows the observed minimum and maximum change across blocks and the median absolute change. Each block contributes one percentage, `100 × (candidate / baseline − 1)`. In an A/A run, the median of the absolute percentages summarizes the typical difference between two launches of the same build. These descriptive values are available in `--format json` under `pairChanges`, including for short paired runs with too few blocks for a confidence interval. CI uses the interval and the recorded slowdown threshold for its verdict.

Use `--timeline` during collection or replay to see the launch order (AB or BA), both observations, and the candidate change for each block. For example:

```sh
unibench compare baseline/run.json candidate/run.json --timeline --format md
```

For each arm the report compares its median over the first and last halves of the experiment. Each half has the same number of blocks. An odd middle block appears in the table and is omitted from the half medians. A single block has no half comparison. This can reveal a common slowdown across both arms, even when their paired differences are small. Without `--timeline`, every paired comparison still checks the half medians and the AB and BA blocks, and prints a caveat for session drift or a launch order effect that is large next to the threshold and the pair noise. JSON records the numbers and caveats under `stability`. Caveats do not change the verdict. The timeline requires complete, compatible observations from a shared block plan. JSON places the rows and half medians under `timeline`. The CI decision uses the same interval with either output setting.

Two independently collected `run.json` files support a descriptive ratio of medians. A confidence interval for paired effects requires launches collected in the same randomized experiment. Five pairs are insufficient for a finite two-sided 95% interval. Six pairs support the full observed range. Larger experiments can give narrower intervals. Without `--ci`, valid descriptive, inconclusive and regression reports exit zero.

For an intentional backend, Burst or Unity patch change, declare it before collection with `--allow-change` and any of `backend`, `burst`, `unity` and the [player settings](build.md#player-settings), for example `--allow-change backend,unity`. Different build GUIDs are expected. Changes in case identity, parameters, operation count, measured profile, graphics mode, hardware or other recorded conditions block a verdict. Replay uses the recorded policy.

A comparison needs the observed host OS and architecture on both sides. With a blank value, `compare` returns `incompatible`. Individual observations remain available through `report`. Player observations require a nonzero build GUID. Editor observations use `editor`.

## Choose the number of launch pairs with a pilot

Suppose CI treats a slowdown above 5% as a regression. To plan a comparison that can detect a **total 7% slowdown** with 80% modeled power, collect a pilot using the same players and workload:

```sh
unibench pilot --baseline-player A --candidate-player B --case chunks.generate/v1 \
    --blocks 6 --threshold-percent 5 --detect-percent 7 --power 0.8 --max-blocks 100
```

The planning command defaults to six preliminary pairs per case. If a preliminary comparison stops early on quality or compatibility, `preliminary-result.json` records the observed arms and reason. It records the expected number of fresh pairs, launches and seconds in `pilot.json`, and saves a feasible design as `experiment.json`. Execute it with `compare --plan experiment.json --baseline-player A --candidate-player B --ci`. To plan and execute in one job, use `compare --auto --ci`. The `--max-blocks` cap applies to each case.

Use two complete paired run files or suite indexes to size a comparison offline. An archived pilot has no wall-clock estimate. A plan inherits the recorded quality policy. Collect fresh evidence with quality checks for a CI plan if the original experiment was diagnostic. With `--format json`, `pilot` writes the sizing report to stdout and saves it in the pilot directory.

Replaying a pilot can show a ratio and an interval even when the pilot has enough pairs for a decision. UniBench treats these observations as preliminary. A complete, compatible pilot with a finite interval and passing quality checks returns `descriptive` and exits 3 under `compare --ci`. Run the generated plan to collect independent main pairs. The `preliminary` flag travels with the data. Directory names do not determine eligibility.

```sh
unibench pilot baseline/run.json candidate/run.json --detect-percent 7 --format json
```

For batch comparisons, use at least four measured batches per launch. The default quality check needs two batches per half. For exploratory runs with fewer batches, use fixed `--blocks` and `--quality warn` outside CI. A rebuild supplied to `pilot --rebuild-pair` must also meet the required quality checks.

For each arm, inspect the spread of samples within launches, the typical change between the two halves of a launch, and the spread of launch medians. Large within-launch changes warrant inspecting warmup and the time series before extending the run. If launch medians vary across processes, extra fresh pairs sample that variation. For rebuild variation, add `--rebuild-pair BASELINE.json CANDIDATE.json` for each independent rebuild of the same sources and settings. The report lists the medians and paired effect for each build pair, and the build spread: the range of the paired ratio across build pairs when the arms are separate builds or run two distinct cases within each build. A nonzero spread at or above the threshold marks the pilot `buildBound`. The range includes session and sampling variation as well as build differences. A build-bound pilot saves its report, withholds the plan and exits 3. For a one-build A/A pilot the spread uses arm medians from different sessions, which include drift, and is reported without the mark. Supply matching source revision labels when available. The power calculation sizes launches for the primary builds.

The planner uses the default sign interval. It models the observed paired noise at the requested slowdown. The probability is sensitive to pilot size and assumes independent blocks with the same noise distribution in the main experiment. Suites use the recorded family-adjusted interval and require each case to meet the requested power at the common block count. [Calculation and assumptions](design.md#pilot-sizing)

## Run and compare a suite

```sh
unibench run --player Game --all
unibench run --player Game --case chunks.generate/v1 --filter 'monobehaviour.*'
unibench compare --baseline-player GameA --candidate-player GameB --all --blocks 12 --ci --format md
unibench report "artifacts/run-<id>/suite.json" --format md
unibench compare "artifacts/compare-<id>/baseline/suite.json" "artifacts/compare-<id>/candidate/suite.json" --ci --format json
```

Repeat `--case ID` for exact IDs or `--filter GLOB` for case-sensitive patterns. Quote patterns so the shell passes `*` and `?` to UniBench. Both Editor and player filters treat all other characters, including backslashes, literally. Exact IDs and filters can be combined. Each matching ID runs once in ordinal order. `--all` selects the whole catalog. A live suite comparison checks the selected IDs on both players before measurement. An unmatched selector or a difference in the selected sets exits with code 1.

Each case uses fresh player processes and its own randomized pairs. UniBench fixes the family size at the number of selected cases before the first measurement. For three cases at 95% family confidence, each two-sided interval gets one third of the 5% error budget. Use `--family-size N` to reserve a larger family across several CI jobs. A smaller value is rejected. A 95% interval needs at least seven blocks for one case and nine per case for three cases. When a live CI plan cannot produce an interval, `compare --ci` returns 3 with the minimum and zero measured launches. Known counts are checked before opening a player or device. A wildcard may require one baseline catalog probe to determine the family size. Without `--ci`, short runs still collect descriptive paired evidence.

Keep each `suite.json` with its numbered case directories. You can move the whole directory and replay it. Comparing two independently collected run suites gives descriptive effects. The two arm indexes from a live comparison replay the paired intervals and CI verdict.

A single `--case ID` keeps the existing single-run output. A filter or `--all` produces a suite index even when just one case matches.

A failed case keeps its evidence and collection continues with the remaining cases. Suite CI returns 1 for invalid, incomplete or incompatible evidence, otherwise 2 for any regression, otherwise 3 for any undecided case. Exit 0 requires every case to pass.

Build settings also participate in this check. For example, a Release versus Master IL2CPP comparison exits with code 1 unless the experiment declares `--allow-change il2cppCompilerConfiguration`. Other setting names are `il2cppCodeGeneration`, `managedStrippingLevel`, `incrementalGc`, `managedCodeVariant` and `burstSafetyChecks`. A declared backend or Burst change covers settings that become inapplicable with that change. A difference in stripping level requires its own declaration. The player probes whether Burst compiled safety checks into its code. If an enabled Burst player cannot verify the setting, the comparison requires an explicit `--allow-change burstSafetyChecks`.

## Share results

Text reports pick a unit for each group of related values, from ns, µs, ms and s. A median and its range, or the two arms of a comparison, share one unit. Evidence files keep raw ticks, and `--format json` output stays in nanoseconds or milliseconds as recorded.

For a pull request or wiki page, `report --format md` prints a Markdown summary of one or more runs, in the style of BenchmarkDotNet. Settings shared by every run go in the environment block. Settings that differ, such as backend or Unity version, become columns. `compare ... --format md` prints the verdict as a table with the recorded differences and warnings.

```sh
unibench report artifacts/run-*/run.json artifacts/startup-*/run.json --format md
```

This example shows a report captured with 0.1.0. Use the matching CLI to replay archived measurements.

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
| monobehaviour.crowd.update/v1 | objects=5000           | frame      | Update |     1.144 ms/frame |   1.143 ms |    1.145 ms |        2 |         60 frames |
| objects.instantiate-async/v2  | copies=1000,children=8 | operation  | Warm   | 5.646 ms/operation |   5.559 ms |    5.734 ms |        2 | 2 of 3 operations |
| startup                       |                        | startup    |        |        1091.176 ms | 772.249 ms | 1410.103 ms |        2 |          1 launch |
````

Median, Min and Max are taken over launch medians, because each launch is one fresh process. A flag raised by only some launches shows how many, for example `[calibration target missed] ×1`.

`report --format github` and `--format unity` write the same runs for other tools, with times in nanoseconds per unit so values stay comparable from one commit to the next. Each name must appear once, and the runs must share one player and machine.

- `--format github` prints the `customSmallerIsBetter` JSON of [github-action-benchmark](https://github.com/benchmark-action/github-action-benchmark), one entry per case and one more per case with an Allocated value.
- `--format unity` prints the `PerformanceTestResults.json` format of Unity's Performance Testing package, one result per case. Time and directly measured allocations each have one sample per launch. A separate allocation player contributes one allocation sample. Unmeasured fields such as processor count, memory size, GPU name and VSync contain zero or empty placeholders. For the recorded machine conditions use the run files or `compare --format md`. The Markdown header lists shared values and the differences appear below the table.

Timing needs a quiet, unchanging machine, so run benchmarks on a self-hosted runner, not on shared hosted runners. This GitHub Actions workflow builds the base and head of a pull request into separate players, compares them in randomized pairs and fails on a regression beyond the threshold:

```yaml
name: benchmark
on: pull_request
jobs:
  compare:
    runs-on: [self-hosted, windows, unity]
    steps:
      - uses: actions/checkout@v5
        with: { path: head }
      - uses: actions/checkout@v5
        with: { path: base, ref: "${{ github.event.pull_request.base.sha }}" }
      - uses: actions/checkout@v5
        with: { repository: akeit0/UniBench, path: unibench }
      - shell: pwsh
        run: |
          $cli = "unibench/src/UniBench.Cli"
          dotnet build -c Release $cli
          $base = dotnet run --no-build -c Release --project $cli -- build --project base --target win-x64 --backend il2cpp
          $head = dotnet run --no-build -c Release --project $cli -- build --project head --target win-x64 --backend il2cpp
          dotnet run --no-build -c Release --project $cli -- compare --baseline-player $base --candidate-player $head `
            --filter "Sum.*" --threshold-percent 5 --affinity 0xFFFF --ci --format md >> $env:GITHUB_STEP_SUMMARY
```

Pin the UniBench checkout to the release tag that matches the package in your project. `--ci` sets a failing exit code for a regression, and also for an undecided or invalid comparison, and `--format md` writes the verdict table to the job summary. The CLI is built first, so that the captured output of `build` is only the manifest path. Each build reuses its own cached Library after the first run. Choose a threshold above the differences that layout alone produces in your benchmarks, as described in [Compare implementations](benchmarks.md#compare-implementations).
