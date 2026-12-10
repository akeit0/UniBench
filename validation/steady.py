"""Exercise steady-state collection, failure handling and live paired comparison with a fake player."""

import json
import math
import os
from pathlib import Path
import platform
import shutil
import statistics
import tempfile

from startup import build_tools, invoke, read

CASE = "fixture/work"
FRAMES = "fixture/frames"
LOADS = "fixture/load"


def md_table(report):
    """The Markdown table as one dict per row, keyed by column header."""
    lines = [line for line in report.splitlines() if line.startswith("| ")]
    split = lambda line: [cell.strip() for cell in line.strip().strip("|").split(" | ")]
    headers = split(lines[0])
    return [dict(zip(headers, split(line))) for line in lines[1:]]


def check_group_report(cli, output, run):
    """Runs edited into one group: Slow costs twice as much and returns another result. Two parameter
    values check ratios per parameter and the BenchmarkDotNet-like row order."""
    def member(name, baseline, scale, result, cells, build=None):
        edited = json.loads(json.dumps(run))
        case = f"group.{name}(Cells={cells})"
        edited["caseId"] = case
        for trial in edited["trials"]:
            data = trial["data"]
            if build:
                data["player"]["buildGuid"] = build
            data["cases"][0].update(id=case, group="group", baseline=baseline, parameters=f"Cells={cells}")
            for batch in data["pilot"] + data["warmup"] + data["confirmation"] + data["measured"]:
                batch["lastResult"] = result
            for batch in data["measured"]:
                batch["ticks"] *= scale
        path = output / f"group-{name}-{cells}{'-' + build if build else ''}.json"
        path.write_text(json.dumps(edited))
        return path
    files = [member("Slow", False, 2, "43", 256), member("Base", True, 1, "42", 256),
             member("Slow", False, 2, "43", 64), member("Base", True, 1, "42", 64)]
    report = invoke(cli, "report", *files, "--md").stdout
    rows = md_table(report)
    assert [r["Case"] for r in rows] == ["group.Base(Cells=64)", "group.Slow(Cells=64)",
                                         "group.Base(Cells=256)", "group.Slow(Cells=256)"], report
    assert [r["Ratio"] for r in rows] == ["1.00", "2.00", "1.00", "2.00"], report
    assert all(("[result differs from baseline]" in r.get("Flags", "")) == (".Slow" in r["Case"]) for r in rows), report
    # The fixture allocates 24 bytes per invocation of one operation.
    assert all(r["Allocated"] == "24 B/operation" for r in rows) and "Allocated:" in report, report
    assert "Ratio    :" in report
    build = "f931f3ce7ede4e4ea803b77e57ec8f08"
    second = [member("Base", True, 4, "44", 64, build), member("Slow", False, 8, "44", 64, build)]
    rows = md_table(invoke(cli, "report", files[3], *second, "--md").stdout)
    assert sorted(float(r["Ratio"]) for r in rows) == [1, 1, 2]
    assert all("result differs" not in r.get("Flags", "") for r in rows)
    # Two matching baseline runs give no unique denominator.
    rows = md_table(invoke(cli, "report", *second, second[0], "--md").stdout)
    assert all(not r.get("Ratio") for r in rows)
    # A run from another version is rejected with the version this CLI reads.
    older = json.loads(files[1].read_text())
    older["schema"] = 0
    files[1].write_text(json.dumps(older))
    assert "this CLI reads schema 1" in invoke(cli, "report", files[1], code=1).stderr
    missing = json.loads(files[0].read_text())
    del missing["trials"][0]["data"]["cases"][0]["group"]
    files[0].write_text(json.dumps(missing))
    assert "group" in invoke(cli, "report", files[0], code=1).stderr


def run_case(cli, fixture, output, *extra, code=0, scenario=None, case=CASE):
    env = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": scenario} if scenario else None
    result = invoke(cli, "run", "--player", fixture, "--case", case, "--out", output, *extra, code=code, env=env)
    path = Path(result.stdout.splitlines()[0])
    return result, path, read(path)


def check_collection(cli, fixture, output, version):
    listing = invoke(cli, "list", "--player", fixture, "--out", output).stdout
    assert listing.splitlines() == [f"{CASE}\tfixture\t1 operation/invocation", f"{FRAMES}\tfixture\tUpdate per frame",
                                f"{LOADS}\tfixture\tWarm operation"], listing

    result, path, run = run_case(cli, fixture, output, "--launches", 3, "--batches", 4)
    assert run["tool"] == version and len(run["trials"]) == 3
    assert all(len(t["data"]["measured"]) == 4 and t["exitCode"] == 0 for t in run["trials"])
    expected = f"{CASE} (mono), 3 launches × 4 batches: median 1.000 µs/operation (launch medians 1.000–1.000 µs), allocated 24 B/operation"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    settings = "Settings: mono release player, release scripts, stripping Disabled, incremental GC enabled"
    assert settings in result.stdout.splitlines() and settings in invoke(cli, "report", path).stdout, result.stdout
    assert "[development player]" not in result.stdout
    # Player settings options configure the build that --project makes, so a prebuilt player rejects them.
    assert "--project" in invoke(cli, "run", "--player", fixture, "--case", CASE, "--stripping", "high", code=1).stderr
    assert "takes debug, release, master" in invoke(cli, "run", "--player", fixture, "--case", CASE, "--il2cpp-config", "fast", code=1).stderr
    assert "apply to --backend il2cpp" in invoke(cli, "build", "--project", output, "--target", "win-x64", "--backend", "mono",
                                                  "--il2cpp-config", "master", code=1).stderr
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-no-allocations")
    assert "allocated" not in result.stdout, result.stdout
    # --quick runs one launch of five batches, and explicit options still apply.
    _, _, quick = run_case(cli, fixture, output, "--quick")
    assert quick["launches"] == 1 and quick["profile"]["measuredBatches"] == 5 and quick["profile"]["warmupBatches"] == 6
    _, _, quick = run_case(cli, fixture, output, "--batches", 7, "--quick")
    assert quick["launches"] == 1 and quick["profile"]["measuredBatches"] == 7
    invoke(cli, "run", "--player", fixture, "--project", output, "--case", CASE, code=1)
    invoke(cli, "run", "--player", fixture, "--backend", "mono", "--case", CASE, code=1)
    # A build manifest stands in for the player it names.
    manifest = output / "build-fixture" / "build.json"
    manifest.parent.mkdir(exist_ok=True)
    manifest.write_text(json.dumps({"playerRelativePath": os.path.relpath(fixture, manifest.parent)}))
    _, _, built = run_case(cli, manifest, output, "--launches", 1, "--batches", 3)
    assert Path(built["executable"]) == Path(fixture).resolve(), built["executable"]

    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-gc")
    assert "[6 gen0 collections in 3/3 batches]" in result.stdout, result.stdout
    assert "gen0" not in invoke(cli, "report", path).stdout
    assert "empty harness is" not in result.stdout
    check_group_report(cli, output, run)
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-harness")
    assert "[empty harness is 50% of the measurement]" in result.stdout, result.stdout
    assert "state may carry" not in result.stdout
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-stateful")
    assert "[result varies between batches; state may carry between invocations]" in result.stdout, result.stdout
    # A cooldown is recorded and becomes a comparison condition.
    result, cooled, cooled_run = run_case(cli, fixture, output, "--launches", 2, "--batches", 3, "--cooldown-ms", 50)
    assert cooled_run["cooldownMs"] == 50
    _, plain, _ = run_case(cli, fixture, output, "--launches", 2, "--batches", 3)
    difference = json.loads(invoke(cli, "compare", plain, cooled, "--json", code=1).stdout)
    assert difference["verdict"] == "incompatible", difference
    assert dict(dimension="cooldownMs", baseline="0", candidate="50", disposition="incompatible") in difference["differences"]

    for scenario, case, message in [
        ("steady-bad-token", CASE, "launch token"),
        ("steady-error", CASE, "Fixture workload failed."),
        ("steady-inconsistent", CASE, "inconsistent steady-state measurements"),
        ("steady-old-protocol", CASE, "The player uses UniBench steady-state protocol 0, but this CLI"),
        (None, "fixture/missing", "Unknown benchmark case: fixture/missing"),
    ]:
        result, path, run = run_case(cli, fixture, output, "--launches", 2, code=1, scenario=scenario, case=case)
        trial, = run["trials"]
        assert message in trial["error"] and message in result.stderr, (scenario, result.stderr)
        replay = invoke(cli, "report", path, code=1)
        assert "Incomplete steady-state launch 1: " in replay.stderr and message in replay.stderr, replay.stderr

    # A setting that batch cases ignore must not make their runs incompatible.
    _, plain, _ = run_case(cli, fixture, output, "--launches", 1)
    _, framed, _ = run_case(cli, fixture, output, "--launches", 1, "--frames", 100)
    unused = json.loads(invoke(cli, "compare", plain, framed, "--json").stdout)
    assert unused["verdict"] == "descriptive" and not unused["differences"], unused

    # The fixture lifetime is part of the measurement, so a different one blocks a verdict.
    conditions = unused["baseline"]["conditions"]
    assert conditions["fixtureMode"] == "none" and "batchBudgetClock" not in conditions, conditions
    changed = read(plain)
    changed["trials"][0]["data"]["cases"][0]["fixtureMode"] = "per-launch"
    modified = output / "launch-fixture.json"
    modified.write_text(json.dumps(changed), encoding="utf-8")
    incompatible = json.loads(invoke(cli, "compare", plain, modified, "--ci", "--json", code=1).stdout)
    assert incompatible["verdict"] == "incompatible"
    assert {d["dimension"] for d in incompatible["differences"]} == {"fixtureMode"}

    # BenchmarkDotNet-style Markdown: one table for several runs, then a legend for units.
    table = invoke(cli, "report", plain, framed, "--md").stdout
    rows = [line for line in table.splitlines() if line.startswith(f"| {CASE}")]
    assert len(rows) == 2 and "1.000 µs/operation" in rows[0], table
    assert "| Case " in table and "-:|" in table and "1 µs" in table and "Host OS:" in table, table
    for case, scope_runs in [(LOADS, "4 of 5 operations")]:
        _, loads, _ = run_case(cli, fixture, output, "--launches", 1, "--operations", 5, case=case)
        assert scope_runs in invoke(cli, "report", loads, "--md").stdout
    report_md = invoke(cli, "compare", plain, framed, "--md").stdout
    assert f"| {CASE} " in report_md and "descriptive" in report_md and "1.000 µs/operation" in report_md, report_md
    assert "Choose --json or --md" in invoke(cli, "compare", plain, framed, "--md", "--json", code=1).stderr

    result, partial, run = run_case(cli, fixture, output, "--launches", 1, "--timeout", 2, code=1, scenario="timeout")
    assert "Timed out after 2 seconds. Check that the Player includes UniBench" in run["trials"][0]["error"]
    # A report over several files names the one that cannot be summarized.
    for extra in [[], ["--md"]]:
        failed = invoke(cli, "report", plain, partial, *extra, code=1)
        assert str(partial) in failed.stderr and "Incomplete" in failed.stderr, failed.stderr
    not_run = output / "not-a-run.json"
    not_run.write_text("{}", encoding="utf-8")
    assert "Not a UniBench run file" in invoke(cli, "report", not_run, code=1).stderr
    print("Passed steady-state collection, failure and replay checks.", flush=True)


def check_frames(cli, fixture, output):
    quick = ["--launches", 2, "--frames", 50, "--warmup-frames", 0]
    result, path, run = run_case(cli, fixture, output, *quick, case=FRAMES)
    assert run["schema"] == 1 and run["metric"] == "player-loop-ns-per-frame"
    comparison = json.loads(invoke(cli, "compare", path, path, "--json").stdout)
    assert comparison["metric"] == run["metric"] and comparison["unit"] == "ns/frame" and not comparison["differences"]
    inconsistent = output / "wrong-metric.json"
    inconsistent.write_text(json.dumps(dict(run, metric="async-ns-per-operation")))
    for args in [("report", inconsistent), ("report", inconsistent, "--md"), ("compare", path, inconsistent)]:
        assert "metric does not match" in invoke(cli, *args, code=1).stderr
    inconsistent.write_text(json.dumps(dict(run, schema=3)))
    assert "Unsupported" in invoke(cli, "compare", path, inconsistent, code=1).stderr
    expected = f"{FRAMES} (mono), 2 launches × 50 frames: median 1.000 µs/frame (Update)"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    assert "phase medians: TimeUpdate 100.000 ns, Initialization 100.000 ns" in result.stdout and "Update 1.000 µs" in result.stdout
    assert "p95 1.000 µs, max 1.000 µs, 2 setup frames, 20.000 ms simulated/frame, 50 fixed steps" in result.stdout, result.stdout
    data = run["trials"][0]["data"]["frames"]
    assert len(data["frameTicks"]) == 50 and len(data["phaseTicks"]) == 50 * len(data["phases"])
    assert "between frames (excluded): median 20.000 ns" in result.stdout and "excluded, median]" not in result.stdout, result.stdout
    # Every frame needs its between-frame time.
    broken_path = output / "broken-frame.json"
    broken = json.loads(json.dumps(run))
    broken["trials"][0]["data"]["frames"]["betweenFrameTicks"] = [1]
    broken_path.write_text(json.dumps(broken))
    assert "inconsistent steady-state measurements" in invoke(cli, "report", broken_path, code=1).stderr

    result, _, _ = run_case(cli, fixture, output, *quick, case=FRAMES, scenario="frames-gap")
    assert "[between-frame time 3.500 µs excluded, median]" in result.stdout, result.stdout

    result, _, _ = run_case(cli, fixture, output, *quick, case=FRAMES, scenario="frames-hitch")
    assert "[5 frames over twice the median]" in result.stdout and "max 10.000 µs" in result.stdout, result.stdout
    assert "[fixed steps varied: 1–2 per frame]" in result.stdout, result.stdout
    result, _, _ = run_case(cli, fixture, output, *quick, case=FRAMES, scenario="steady-gc")
    assert "[25 gen0 collections in 25/50 frames]" in result.stdout, result.stdout
    result, _, run = run_case(cli, fixture, output, *quick, case=FRAMES, scenario="steady-inconsistent", code=1)
    assert "inconsistent steady-state measurements" in run["trials"][0]["error"]
    print("Passed frame summary, phase breakdown, hitch, collection and consistency checks.", flush=True)


def check_operations(cli, fixture, output):
    quick = ["--launches", 2, "--operations", 5]
    result, path, run = run_case(cli, fixture, output, *quick, case=LOADS)
    expected = f"{LOADS} (mono), 2 launches × 5 operations: median 1.000 µs/operation (Warm)"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    line = ("first 5.000 µs, warm median 1.000 µs (range 1.000–1.000 µs), frames spanned 1–3, "
            "completion by callback, loading priority BelowNormal")
    assert line in result.stdout, result.stdout
    result, _, _ = run_case(cli, fixture, output, *quick, case=LOADS, scenario="steady-gc")
    assert "[5 gen0 collections in 5/5 operations]" in result.stdout, result.stdout
    result, _, run = run_case(cli, fixture, output, *quick, case=LOADS, scenario="steady-inconsistent", code=1)
    assert "inconsistent steady-state measurements" in run["trials"][0]["error"]
    print("Passed operation summary, cold-first reporting, collection and consistency checks.", flush=True)


def check_allocations(cli, fixture, output):
    """A player that cannot count allocations, with an allocation player for the Allocated column."""
    counter = output / "allocation-fixture"
    shutil.copytree(fixture.parent, counter)
    (counter / "allocation-player").touch()
    allocation_player = counter / fixture.name
    extra = ["--launches", 2, "--batches", 3, "--allocation-player", allocation_player]
    result, path, run = run_case(cli, fixture, output, *extra, scenario="steady-no-allocations")
    launch = run["allocations"]["launch"]["data"]
    assert launch["allocationCounter"] == "frame" and launch["player"]["development"], launch["player"]
    assert run["allocations"]["profile"]["measuredBatches"] == 5 and run["allocations"]["executable"] == str(allocation_player.resolve())
    # Another thread allocates in all but one batch. The smallest batch is the workload's own 32 bytes.
    expected = f"{CASE} (mono), 2 launches × 3 batches: median 1.000 µs/operation (launch medians 1.000–1.000 µs), allocated 32 B/operation (allocation player)"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    rows = md_table(invoke(cli, "report", path, "--md").stdout)
    assert rows[0]["Allocated"] == "32 B/operation", rows
    assert "Unity tracked memory delta" not in rows[0]
    tracked, tracked_path, tracked_run = run_case(cli, fixture, output, *extra, "--tracked-memory")
    samples = tracked_run["allocations"]["launch"]["data"]["trackedMemoryDeltaBytes"]
    assert all(not trial["data"]["trackedMemoryDeltaBytes"] for trial in tracked_run["trials"])
    assert len(samples) == len(tracked_run["allocations"]["launch"]["data"]["measured"])
    delta = f"{statistics.median(samples):g} B/batch"
    assert min(samples) < 0 < max(samples) and delta in tracked.stdout
    assert md_table(invoke(cli, "report", tracked_path, "--md").stdout)[0]["Unity tracked memory delta"] == delta
    # The timed launches come from the release player.
    assert "Player: release" in invoke(cli, "report", path, "--md").stdout
    # The allocation player must be one, and must match the measured player.
    result = invoke(cli, "run", "--player", fixture, "--case", CASE, "--out", output, *extra[:4],
                    "--allocation-player", fixture, code=1)
    assert "did not run in an allocation player" in result.stderr, result.stderr
    edited = json.loads(path.read_text())
    edited["allocations"]["launch"]["data"]["player"]["cpu"] = "other"
    tampered = output / "allocations-tampered.json"
    tampered.write_text(json.dumps(edited))
    assert "allocation player differs" in invoke(cli, "report", tampered, code=1).stderr
    # Frame cases have no allocation launch.
    result, _, frames = run_case(cli, fixture, output, "--launches", 1, "--frames", 20, "--warmup-frames", 0,
                                 "--allocation-player", allocation_player, case=FRAMES)
    assert frames.get("allocations") is None and "allocation counts cover batch cases" in result.stderr, result.stderr
    # --allocations builds the allocation player, so it needs --project.
    assert "--allocation-player" in invoke(cli, "run", "--player", fixture, "--case", CASE, "--allocations", code=1).stderr
    # An allocation player can also be timed directly. Its own frame counter fills the column.
    result, _, own = run_case(cli, allocation_player, output, "--launches", 1, "--batches", 3)
    assert "allocated 32 B/operation" in result.stdout and "(allocation player)" not in result.stdout, result.stdout
    # Timings from a development player are flagged, as they do not represent a release player.
    assert "[development player]" in result.stdout and "mono development player" in result.stdout, result.stdout
    assert own["trials"][0]["data"]["player"]["development"] and own.get("allocations") is None
    print("Passed allocation player, mismatch and frame-case checks.")


def check_paired(cli, fixture, output):
    # A copy with a 10% higher synthetic cost is a known regression with identical recorded conditions.
    slower = output / "slower"
    shutil.copytree(fixture.parent, slower)
    (slower / "cost.txt").write_text("1100", encoding="utf-8")
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", CASE, "--blocks", 8, "--seed", 7, "--batches", 3, "--out", output,
                    "--ci", "--json", code=2, timeout=180)
    live = json.loads(result.stdout)
    assert live["verdict"] == "regression" and math.isclose(live["effectRatio"], 1.1), live
    assert live["interval"]["lowerRank"] == 1 and not live["differences"]
    root = Path(live["baseline"]["path"]).parents[1]
    assert read(root / "comparison.json") == live
    baseline, candidate = (read(root / arm / "run.json") for arm in ("baseline", "candidate"))
    order = baseline["pairing"]["order"]
    assert sorted(order) == list("AAAABBBB") and candidate["pairing"]["order"] == order
    for i, arm in enumerate(order):
        first, second = (baseline, candidate) if arm == "A" else (candidate, baseline)
        assert first["trials"][i]["sequence"] == 2 * i + 1 and second["trials"][i]["sequence"] == 2 * i + 2
    replay = invoke(cli, "compare", live["baseline"]["path"], live["candidate"]["path"], "--ci", "--json", code=2)
    assert json.loads(replay.stdout) == live
    table = invoke(cli, "compare", live["baseline"]["path"], live["candidate"]["path"], "--ci", "--md", code=2).stdout
    row = next(line for line in table.splitlines() if line.startswith(f"| {CASE} "))
    assert "1.000 µs/operation" in row and "1.100 µs/operation" in row and "1.1000×" in row and "+10.00%" in row, table
    assert "| regression" in row and "Interval coverage" in table, table

    # The same gate applies to the Update phase of a frame case.
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", FRAMES, "--blocks", 6, "--seed", 11, "--frames", 30, "--warmup-frames", 0,
                    "--out", output, "--ci", "--json", code=2, timeout=180)
    frames = json.loads(result.stdout)
    assert frames["verdict"] == "regression" and math.isclose(frames["effectRatio"], 1.1) and frames["unit"] == "ns/frame"
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", LOADS, "--blocks", 6, "--seed", 13, "--operations", 3, "--out", output,
                    "--ci", "--json", code=2, timeout=180)
    loads = json.loads(result.stdout)
    assert frames["metric"] == "player-loop-ns-per-frame" and loads["metric"] == "async-ns-per-operation"
    assert loads["verdict"] == "regression" and math.isclose(loads["effectRatio"], 1.1) and loads["unit"] == "ns/operation"
    print("Passed live paired collection, schedule and replay checks.", flush=True)

    arms = ["--baseline-player", fixture, "--candidate-player", slower / fixture.name, "--out", output,
            "--seed", 7, "--frames", 12, "--operations", 3, "--batches", 3, "--ci", "--json"]
    selection = ["--filter", "fixture/*", "--case", CASE]
    assert "smaller than" in invoke(cli, "compare", *arms, *selection, "--family-size", 2, code=1).stderr
    assert "matched no cases" in invoke(cli, "run", "--player", fixture, "--out", output, "--filter", "missing*", code=1).stderr
    repeated = invoke(cli, "run", "--player", fixture, "--case", CASE, "--case", CASE, "--launches", 1, "--out", output)
    assert read(Path(repeated.stdout.splitlines()[0]))["cases"] == [CASE]
    adjusted = json.loads(invoke(cli, "compare", *arms, "--all", "--blocks", 6, code=3).stdout)
    assert adjusted["gate"]["familySize"] == 3 and all(c["verdict"] == "insufficient" for c in adjusted["cases"])
    larger = json.loads(invoke(cli, "compare", *arms, "--filter", "fixture/w?rk", "--family-size", 5, "--blocks", 1, code=3).stdout)
    assert len(larger["cases"]) == 1 and larger["cases"][0]["comparison"]["gate"]["familySize"] == 5
    family = json.loads(invoke(cli, "compare", *arms, *selection, "--blocks", 8, code=2).stdout)
    assert family["gate"]["familySize"] == 3 and family["verdict"] == "regression"
    assert [c["caseId"] for c in family["cases"]] == sorted([CASE, LOADS, FRAMES])
    assert all(c["comparison"]["interval"]["lower"] > 1.05 for c in family["cases"])
    indexes = [family["baseline"], family["candidate"]]
    assert json.loads(invoke(cli, "compare", *indexes, "--ci", "--json", code=2).stdout) == family
    md = invoke(cli, "compare", *indexes, "--ci", "--md", code=2).stdout
    assert "family size 3" in md and all(f"| {case} " in md for case in [CASE, LOADS, FRAMES])
    assert "recorded" in invoke(cli, "compare", *indexes, "--family-size", 4, code=1).stderr
    arm = Path(indexes[1])
    original = read(arm)
    arm.write_text(json.dumps(dict(original, cases=original["cases"][:-1])), encoding="utf-8")
    assert "case sets differ" in invoke(cli, "compare", *indexes, code=1).stderr
    arm.write_text(json.dumps(original), encoding="utf-8")
    (arm.parent / "case-0001/run.json").unlink()
    missing = json.loads(invoke(cli, "compare", *indexes, "--ci", "--json", code=1).stdout)
    assert missing["verdict"] == "invalid" and missing["gate"]["familySize"] == 3
    assert [c["verdict"] for c in missing["cases"]] == ["invalid", "regression", "regression"]
    failure = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "suite-frame-error"}
    failed_suite = invoke(cli, "run", "--all", "--launches", 1, "--player", fixture, "--out", output, env=failure, code=1)
    index = Path(failed_suite.stdout.splitlines()[0])
    assert read(index)["cases"] == sorted([CASE, FRAMES, LOADS])
    assert read(index.parent / "case-0001/run.json")["trials"][0]["error"]
    assert read(index.parent / "case-0003/run.json")["trials"][0]["error"] is None
    # The summary table still covers the cases that completed and names the failed one.
    assert [r["Case"] for r in md_table(failed_suite.stdout)] == [LOADS, CASE], failed_suite.stdout
    assert f"Failed and left out: {FRAMES}" in failed_suite.stdout, failed_suite.stdout
    resumed = json.loads(invoke(cli, "compare", *arms, "--all", "--blocks", 2, env=failure, code=1).stdout)
    assert [c["verdict"] for c in resumed["cases"]] == ["incomplete", "insufficient", "insufficient"]
    assert resumed["gate"]["familySize"] == 3
    (slower / "omit-frames").touch()
    mismatch = invoke(cli, "compare", *arms, "--all", code=1)
    assert "Baseline only [fixture/frames]" in mismatch.stderr
    print("Passed automatic family size, regression, insufficient evidence, missing cases and replay checks.", flush=True)


def main():
    if platform.system() not in ("Windows", "Darwin"):
        raise SystemExit("Run steady-state collection on Windows or macOS.")
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="steady-validation-", dir=artifacts))
    print(f"Steady-state evidence: {output}", flush=True)
    cli, fixture = build_tools(root)
    version = invoke(cli, "--version").stdout.strip()
    check_collection(cli, fixture, output, version)
    check_frames(cli, fixture, output)
    check_operations(cli, fixture, output)
    check_allocations(cli, fixture, output)
    check_paired(cli, fixture, output)


if __name__ == "__main__":
    main()
