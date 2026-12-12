"""Validate sample-size planning against direct binomial enumeration and the live collector."""

from archive import read, write
from balanced_sign import tails
import json
import math
import os
import shutil
from pathlib import Path
import tempfile
import uuid

from startup import build_tools, invoke


def modeled_power(n, p, family=1):
    # Enumerate the event that the lower exact sign bound clears the slowdown threshold.
    worst, total = tails(n)
    return sum(math.comb(n, k) * (1 - p) ** k * p ** (n - k) for k in range(n + 1)
               if 40 * family * worst[k] <= total)


def check_length_modes(cli, player, output):
    def run(*args, **kwargs):
        return invoke(cli, "run", "--player", player, "--case", "fixture/work", "--out", output, *args, **kwargs)

    for command in ("doctor", "build", "list", "run", "startup", "report"):
        assert f"unibench {command} " in invoke(cli, command, "--help").stdout
    short = read(Path(run("--short").stdout.splitlines()[0]))
    assert short["launches"] == 1 and short["profile"]["warmupMs"] == 100 and short["profile"]["measuredBatches"] == 5
    assert read(Path(run("--short", "--batches", 9).stdout.splitlines()[0]))["profile"]["measuredBatches"] == 9
    too_few = Path(run("--batches", 3, code=3).stdout.splitlines()[0])
    assert read(too_few)["verdict"] == "insufficient" and read(too_few)["mainLaunches"] == 0
    assert "at least 4" in invoke(cli, "report", too_few).stdout
    auto_path = Path(run("--budget", 30, "--precision-percent", 1).stdout.splitlines()[0])
    assert auto_path.name == "auto.json"
    auto = read(auto_path)
    assert auto["verdict"] == "precise" and auto["median"] == auto["lower"] == auto["upper"]
    assert auto["pilotLaunches"] == 3 and auto["mainLaunches"] == 6 and auto["relativePrecision"] == .01
    assert len(read(auto_path.parent / "run.json")["trials"]) == 6 and read(auto_path.parent / "preliminary/run.json")["launches"] == 3
    preliminary = auto_path.parent / "preliminary/run.json"
    moved = output / "sizing-only.json"
    write(moved, read(preliminary))
    for fmt in ("github", "unity"):
        assert "preliminary" in invoke(cli, "report", moved, "--format", fmt, code=1).stderr
        mixed = invoke(cli, "report", moved, auto_path, "--format", fmt)
        assert json.loads(mixed.stdout) == json.loads(invoke(cli, "report", auto_path, "--format", fmt).stdout)
    for fmt in ("text", "md"):
        assert "preliminary" in invoke(cli, "report", moved, "--format", fmt).stdout.lower()
    tiny = Path(shutil.copytree(player.parent, output / "tiny-player")) / player.name
    (tiny.parent / "cost.txt").write_text("1")
    run_tiny = invoke(cli, "run", "--player", tiny, "--case", "fixture/work", "--target-ms", 1, "--out", output, code=3)
    pilot_only = Path(run_tiny.stdout.splitlines()[0])
    assert read(pilot_only)["mainLaunches"] == 0
    for fmt in ("github", "unity"):
        mixed = invoke(cli, "report", pilot_only, auto_path, "--format", fmt)
        assert "preliminary-only" in mixed.stderr
        assert json.loads(mixed.stdout) == json.loads(invoke(cli, "report", auto_path, "--format", fmt).stdout)
    pinned_path = Path(run("--warmup-ms", 250, "--target-ms", 17, "--measurement-ms", 95).stdout.splitlines()[0])
    pinned = read(pinned_path)["profile"]
    assert pinned["targetMs"] == 17 and pinned["measuredBatches"] == 6
    assert pinned_path.name == "auto.json" and read(pinned_path)["verdict"] == "precise"
    assert "--short" in run("--short", "--launches", 5, code=1).stderr
    for removed in ("--auto", "--quick"):
        assert "Unknown option" in run(removed, code=1).stderr
    for fmt in ("text", "md"):
        summary = invoke(cli, "report", auto_path, "--format", fmt).stdout
        raw = invoke(cli, "report", auto_path.parent / "run.json", "--format", fmt).stdout
        assert "precise" in raw and "1%" in raw and "95% median interval" in summary
        assert "[1000, 1000] ns/operation" in raw
    changed = read(auto_path)
    changed["upper"] *= 2
    altered = auto_path.with_name("altered.json")
    write(altered, changed)
    assert "disagrees" in invoke(cli, "report", altered, code=1).stderr
    arms = ["compare", "--baseline-player", player, "--candidate-player", player, "--case", "fixture/work",
            "--ci", "--format", "json", "--out", output]
    fixed = json.loads(invoke(cli, *arms, "--short", "--blocks", 7).stdout)
    assert fixed["gate"]["checkMeasurementQuality"] and fixed["pairChanges"]["count"] == 7
    assert read(Path(fixed["baseline"]["path"]))["profile"]["measuredBatches"] == 5
    # One early shift can be noise. A repeated directional shift within candidate launches
    # can imitate a slowdown even with a narrow paired interval.
    steady = json.loads(invoke(cli, *arms).stdout)
    a, b = [Path(steady[arm]["path"]) for arm in ("baseline", "candidate")]
    shifted = output / "front-loaded.json"
    data = read(b)
    for i, trial in enumerate(data["trials"]):
        batches = trial["data"]["measured"]
        for sample in batches[:(len(batches) + 1) // 2]:
            sample["ticks"] = round(1.20 * sample["ticks"])
        if i not in (0, 11):
            continue
        write(shifted, data)
        replay = json.loads(invoke(cli, "compare", a, shifted, "--ci", "--format", "json",
                                   code=3 if i == 11 else 0).stdout)
        if i == 0:
            assert "same direction" not in replay["reason"]
        else:
            assert replay["verdict"] == "inconclusive" and "same direction" in replay["reason"]
    assert math.isclose(replay["effectRatio"], 1.1) and math.isclose(replay["interval"]["lower"], 1.1)

    # A failed warmup cannot be repaired by more pairs. Replay uses the original plan.
    failed = json.loads(invoke(cli, *arms, "--target-ms", 1, "--warmup-ms", 60000, code=3).stdout)
    assert failed["verdict"] == "inconclusive" and "Warmup" in failed["reason"] and failed["interval"] is None
    assert failed["pairChanges"]["count"] == 1 and failed["effectRatio"] == 1
    sources = [failed[arm]["path"] for arm in ("baseline", "candidate")]
    assert all(read(Path(path))["launches"] == 12 for path in sources)
    assert json.loads(invoke(cli, "compare", *sources, "--ci", "--format", "json", code=3).stdout) == failed
    split = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "steady-split-pairs"}
    locked = json.loads(invoke(cli, *arms, env=split, code=3).stdout)
    assert locked["pairChanges"]["count"] == 4 and locked["interval"] is None
    assert "Every possible completed interval" in locked["reason"]
    files = [locked[arm]["path"] for arm in ("baseline", "candidate")]
    assert json.loads(invoke(cli, "compare", *files, "--format", "json").stdout) == locked
    full = json.loads(invoke(cli, *(arg for arg in arms if arg != "--ci"), env=split).stdout)
    assert full["pairChanges"]["count"] == 12 and full["interval"]["lower"] == 1 and full["interval"]["upper"] == 2
    drift = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "steady-front-loaded"}
    early = json.loads(invoke(cli, *arms, "--timeline", env=drift, code=3).stdout)
    assert early["pairChanges"]["count"] == 7 and len(early["timeline"]["blocks"]) == 7
    assert early["interval"] is None and early["effectRatio"] == 1 and "same direction" in early["reason"]
    exploratory = json.loads(invoke(cli, *(arg for arg in arms if arg != "--ci"), "--quality", "warn", env=drift).stdout)
    assert exploratory["pairChanges"]["count"] == 12 and exploratory["effectRatio"] == 1
    assert any("same direction" in warning for warning in exploratory["baseline"]["warnings"])
    rejected_pilot = json.loads(invoke(cli, *arms, "--auto", "--target-ms", 1, "--warmup-ms", 60000, code=3).stdout)
    assert rejected_pilot["pairChanges"]["count"] == 1 and read(Path(rejected_pilot["baseline"]["path"]))["pairing"]["preliminary"]
    different = Path(shutil.copytree(player.parent, output / "development")) / player.name
    (different.parent / "allocation-player").touch()
    mismatch = json.loads(invoke(cli, *arms[:3], "--candidate-player", different,
                                 *arms[5:], code=1).stdout)
    assert mismatch["verdict"] == "incompatible" and all(mismatch[arm]["launches"]["attempted"] == 1 for arm in ("baseline", "candidate"))
    before = set(output.iterdir())
    floor = json.loads(invoke(cli, *arms, "--budget", 2, "--cooldown-ms", 300, code=3).stdout)
    assert floor["measuredLaunches"] == 0 and "7.2 seconds" in floor["reason"]
    assert "cooldowns" in run("--budget", 2, "--cooldown-ms", 300, code=3).stderr
    auto_floor = json.loads(invoke(cli, *arms, "--auto", "--budget", 4, "--cooldown-ms", 200, code=3).stdout)
    assert auto_floor["measuredLaunches"] == 0 and "42 required cooldowns" in auto_floor["reason"]
    assert before == set(output.iterdir())
    assert "require measurement quality" in invoke(cli, *arms, "--quality", "warn", code=1).stderr
    diagnostic = json.loads(invoke(cli, *(x for x in arms if x != "--ci"), "--quality", "warn", "--blocks", 7).stdout)
    sources = [diagnostic[arm]["path"] for arm in ("baseline", "candidate")]
    assert diagnostic["verdict"] == "no-regression"
    replay = json.loads(invoke(cli, "compare", *sources, "--ci", "--format", "json", code=3).stdout)
    assert replay["verdict"] == "inconclusive" and "recorded gate" in replay["reason"]
    warn_plan = output / "diagnostic-plan.json"
    write(warn_plan, json.loads(invoke(cli, "plan", *sources).stdout))
    stopped = json.loads(invoke(cli, "compare", "--plan", warn_plan, "--baseline-player", player, "--candidate-player", player,
                                "--ci", "--format", "json", "--out", output, code=3).stdout)
    assert stopped["measuredLaunches"] == 0 and "quality" in stopped["reason"]
    actual = json.loads(invoke(cli, *arms, "--auto", "--budget", 30).stdout)
    assert actual["verdict"] == "no-regression" and actual["gate"]["checkMeasurementQuality"]
    a, b = [Path(actual[arm]["path"]) for arm in ("baseline", "candidate")]
    assert json.loads(invoke(cli, "compare", a, b, "--ci", "--format", "json").stdout) == actual
    # Force an overwhelming empty harness in one main arm. The saved quality policy also acts on replay.
    dominated = read(a)
    for trial in dominated["trials"]:
        for batch in trial["data"]["harness"]:
            batch["ticks"] = trial["data"]["measured"][0]["ticks"]
    path = output / "dominated.json"
    write(path, dominated)
    assert json.loads(invoke(cli, "compare", path, b, "--ci", "--format", "json", code=3).stdout)["verdict"] == "inconclusive"
    skipped = json.loads(invoke(cli, *arms, "--auto", "--max-blocks", 6, code=3).stdout)
    assert skipped["minimumBlocks"] == 7 and skipped["measuredLaunches"] == 0
    impossible = json.loads(invoke(cli, *arms, "--auto", "--max-blocks", 7, code=3).stdout)
    assert impossible["minimumBlocks"] == 15 and impossible["measuredLaunches"] == 0
    slow = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "timeout"}
    assert "budget" in run("--short", "--budget", 1, env=slow, code=3, timeout=10).stderr
    before = set(output.iterdir())
    assert "budget" in run("--budget", 1, env=slow, code=3, timeout=10).stderr
    interrupted, = set(output.iterdir()) - before
    partial = read(interrupted / "auto.json")
    assert partial["verdict"] == "incomplete" and partial["plannedLaunches"] is None and partial["mainLaunches"] == 0
    assert partial["pilotLaunches"] == len(read(interrupted / "preliminary/run.json")["trials"])
    budgeted = json.loads(invoke(cli, *arms, "--auto", "--budget", 1, env=slow, code=3, timeout=10).stdout)
    assert budgeted["verdict"] == "insufficient" and "budget" in budgeted["reason"]


def main():
    root = Path(__file__).resolve().parents[1]
    cli, player = build_tools(root)
    (root / "artifacts").mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="pilot-validation-", dir=root / "artifacts"))
    common = ["--detect-percent", 10, "--out", output, "--format", "json"]
    live = ["--baseline-player", player, "--candidate-player", player, "--case", "fixture/work",
            "--blocks", 8, "--batches", 4, "--seed", 17]
    assert "Missing value for --case" in invoke(cli, "pilot", "--case", "--run", "fixture/work", *common, code=1).stderr
    preview = json.loads(invoke(cli, "pilot", *live, *common).stdout)
    sources = [Path(preview[k]) for k in ("baseline", "candidate")]
    # Eight valid pairs support a finite interval, but they were used for sizing.
    exploratory = json.loads(invoke(cli, "compare", *sources, "--format", "json").stdout)
    assert exploratory["verdict"] == "descriptive" and "Preliminary" in exploratory["reason"]
    assert exploratory["effectRatio"] == 1 and exploratory["interval"]["lower"] == 1
    moved = [output / f"pilot-{i}.json" for i in range(2)]
    for source, dest in zip(sources, moved):
        write(dest, read(source))
    replay = json.loads(invoke(cli, "compare", *moved, "--ci", "--format", "json", code=3).stdout)
    assert replay["verdict"] == "descriptive" and replay["interval"] == exploratory["interval"]
    planned = Path(preview["planPath"])
    assert planned.is_file() and not (planned.parent / "main").exists()
    assert preview["pilotSeconds"] > 0 and preview["estimatedMainSeconds"] > 0
    case, = preview["cases"]
    p = 9 / 10
    assert case["estimatedSignProbability"] == p and case["aboveThreshold"] == 8
    size = next(n for n in range(1, 100) if modeled_power(n, p) >= 0.8)
    assert preview["recommendedBlocks"] == size and preview["mainLaunches"] == 2 * size
    assert math.isclose(case["estimatedPower"], modeled_power(size, p))
    assert case["baseline"]["withinLaunchMadPercent"] == case["baseline"]["withinLaunchHalfChangePercent"] == 0
    assert "must exceed" in invoke(cli, "pilot", *sources, "--detect-percent", 5, code=1).stderr
    assert "6 pilot blocks" in invoke(cli, "pilot", *common, "--baseline-player", player, "--candidate-player", player,
                                      "--startup", "--blocks", 1, code=1).stderr
    capped = json.loads(invoke(cli, "pilot", *sources, *common, "--max-blocks", size - 1, code=3).stdout)
    assert capped["recommendedBlocks"] is None and capped["planPath"] is None and capped["estimatedMainSeconds"] is None

    before = set(output.iterdir())
    refused = json.loads(invoke(cli, "pilot", *live, *common, "--max-blocks", 1, code=3).stdout)
    assert refused["measuredLaunches"] == 0 and refused["minimumBlocks"] == 7 and set(output.iterdir()) == before
    bad = read(sources[1])
    for trial in bad["trials"]:
        trial["data"]["cases"][0]["inputId"] = "changed-corpus"
    changed_input = output / "changed-case.json"
    write(changed_input, bad)
    assert "incompatible" in invoke(cli, "pilot", sources[0], changed_input, *common, code=1).stderr

    # Uncertainty arises at distinct levels. Supply an explicitly independent pair of synthetic rebuilds.
    copies = [output / "rebuilt-a.json", output / "rebuilt-b.json"]
    experiment = str(uuid.uuid4())
    for source, dest in zip(sources, copies):
        run = read(source)
        run["pairing"]["experiment"] = experiment
        for trial in run["trials"]:
            trial["data"]["player"]["buildGuid"] = "2" * 32
            for batch in trial["data"]["measured"]:
                batch["ticks"] *= 2
        write(dest, run)
    rebuilt = json.loads(invoke(cli, "pilot", *sources, *common, "--rebuild-pair", *copies).stdout)
    for trial in run["trials"]:
        for batch in trial["data"]["measured"][len(trial["data"]["measured"]) // 2:]:
            batch["ticks"] *= 2
    write(dest, run)
    assert "halves differ" in invoke(cli, "pilot", *sources, *common, "--rebuild-pair", *copies, code=1).stderr
    b1, b2 = rebuilt["cases"][0]["buildPairs"]
    assert b1["pairedRatio"] == b2["pairedRatio"] and b2["baselineMedian"] == 2 * b1["baselineMedian"]
    assert "independently rebuilt" in invoke(cli, "pilot", *sources, *common, "--rebuild-pair", *sources, code=1).stderr
    # One build on both arms: arm medians from separate sessions are descriptive.
    spread = rebuilt["cases"][0]["buildSpread"]
    assert math.isclose(spread["percent"], 100) and not spread["exceedsThreshold"] and not rebuilt["buildBound"]

    # Separately built arms: a rebuild that moves the paired ratio by 10% exceeds the 5% gate.
    def synthetic(name, guids, experiment, candidate_factor):
        paths = []
        for source, guid, factor in zip(sources, guids, (1, candidate_factor)):
            run = read(source)
            run["pairing"]["experiment"] = experiment
            for trial in run["trials"]:
                trial["data"]["player"]["buildGuid"] = guid
                for batch in trial["data"]["measured"]:
                    batch["ticks"] = round(batch["ticks"] * factor)
            path = output / f"{name}-{guid}.json"
            write(path, run)
            paths.append(path)
        return paths
    primary = synthetic("primary", ["a1" * 16, "b1" * 16], str(uuid.uuid4()), 1)
    shifted = synthetic("rebuild", ["a2" * 16, "b2" * 16], str(uuid.uuid4()), 1.1)
    bound = json.loads(invoke(cli, "pilot", *primary, *common, "--rebuild-pair", *shifted, code=3).stdout)
    spread = bound["cases"][0]["buildSpread"]
    assert bound["buildBound"] and spread["exceedsThreshold"] and math.isclose(spread["percent"], 10, abs_tol=0.01)
    assert "Paired ratios across rebuilds" in invoke(cli, "pilot", *primary, *common, "--rebuild-pair", *shifted, code=3).stderr

    # Within-player case pairs retain an implementation ratio even though both arms share one GUID.
    pair_env = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "case-pair"}
    cases = json.loads(invoke(cli, "compare", "--player", player, "--baseline-case", "fixture/work",
                              "--candidate-case", "fixture/alternative", "--blocks", 8, "--seed", 17,
                              "--batches", 4, "--target-ms", 25, "--warmup-ms", 250, "--warmup-batches", 6, "--out", output, "--format", "json", env=pair_env).stdout)
    case_sources = [Path(cases[arm]["path"]) for arm in ("baseline", "candidate")]
    experiment = str(uuid.uuid4())
    for arm, path in zip(("baseline", "candidate"), case_sources):
        run = read(path)
        run["pairing"]["experiment"] = experiment
        for t in run["trials"]:
            t["data"]["player"]["buildGuid"] = "3" * 32
            if arm == "candidate":
                for batch in t["data"]["measured"]:
                    batch["ticks"] = round(1.1 * batch["ticks"])
        write((output / f"case-{arm}.json"), run)
    case_rebuild = [output / f"case-{arm}.json" for arm in ("baseline", "candidate")]
    check = json.loads(invoke(cli, "pilot", *case_sources, *common, "--rebuild-pair", *case_rebuild, code=3).stdout)
    assert check["buildBound"] and math.isclose(check["cases"][0]["buildSpread"]["percent"], 10, abs_tol=0.01)

    ci = invoke(cli, "pilot", "--player", player, "--baseline-case", "fixture/work", "--candidate-case", "fixture/alternative",
                "--blocks", 8, "--seed", 17, "--batches", 4, *common, "--rebuild-pair", *case_rebuild,
                env=pair_env, code=3)
    report = json.loads(ci.stdout)
    assert report["buildBound"] and report["planPath"] is None

    # A known source mismatch must not be attributed to build variation, even without revision labels.
    provenance = dict(benchmarkCommit="abc", benchmarkWorktree="dirty", builderCommit="", builderVersion="",
                      builderWorktree="", builderModuleId="", stagedInputs="", packageSources="", benchmarkChanges="sha256:" + "a" * 64)
    for path in case_rebuild:
        run = read(path)
        for trial in run["trials"]:
            trial["data"]["player"]["provenance"] = provenance
        write(path, run)
    assert "source provenance" in invoke(cli, "pilot", *case_sources, *common, "--rebuild-pair", *case_rebuild, code=1).stderr

    # A spread of known paired effects must affect the recommendation; batches within a launch stay together.
    noisy = read(sources[1])
    for trial, factor in zip(noisy["trials"], [0.88, 0.92, 0.98, 1, 1, 1.02, 1.08, 1.12]):
        for batch in trial["data"]["measured"]:
            batch["ticks"] = round(batch["ticks"] * factor)
    changed = output / "noisy.json"
    write(changed, noisy)
    noisier = json.loads(invoke(cli, "pilot", sources[0], changed, *common).stdout)
    assert noisier["recommendedBlocks"] > size and noisier["cases"][0]["aboveThreshold"] == 6

    for removed in ("--ask", "--run", "--ci"):
        assert "pilot only creates plans" in invoke(cli, "pilot", *live, *common, removed, code=1).stderr
    gated = json.loads(invoke(cli, "compare", "--plan", planned, "--baseline-player", player, "--candidate-player", player,
                              "--out", output, "--format", "json", "--ci").stdout)
    main_path = Path(gated["baseline"]["path"])
    assert gated["verdict"] == "no-regression" and gated["pairChanges"]["count"] == preview["recommendedBlocks"]
    assert read(main_path)["pairing"]["experiment"] != read(sources[0])["pairing"]["experiment"]

    check_length_modes(cli, player, output)
    suite = json.loads(invoke(cli, "pilot", "--baseline-player", player, "--candidate-player", player, "--all",
                              "--blocks", 6, "--frames", 10, "--operations", 3, "--batches", 4, *common).stdout)
    suite_n = next(n for n in range(1, 100) if modeled_power(n, 7/8, 3) >= 0.8)
    assert len(suite["cases"]) == 3 and suite["mainLaunches"] == 6 * suite_n
    assert read(Path(suite["planPath"]))["settings"]["gate"]["familySize"] == 3
    print("Passed independent pilot power, suite, rebuild, cost limit, reporting and main collection checks.")


if __name__ == "__main__":
    main()
