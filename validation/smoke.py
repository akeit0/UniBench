"""Build a disposable Unity project and check the installed host/player combination."""

import argparse
import hashlib
import json
from pathlib import Path
import platform
import shutil
import statistics
import subprocess
import sys
import tempfile

from startup import check_median, check_player


def check_frames(cli, player, output, backend):
    options = ["--player", str(player), "--headless", "--out", str(output)]
    catalog = subprocess.check_output(cli + ["list", *options], encoding="utf-8").splitlines()
    assert "monobehaviour.crowd.update/v1\tobjects=5000\tUpdate per frame" in catalog, catalog

    def run_frames(case, *extra, success=True):
        run = subprocess.run(cli + ["run", *options, "--case", case, "--launches", "2", "--frames", "120",
                                    "--warmup-frames", "30", *extra], encoding="utf-8", stdout=subprocess.PIPE)
        assert (run.returncode == 0) == success, (case, run.returncode, run.stdout)
        print(run.stdout, end="", flush=True)
        return run.stdout, json.loads(Path(run.stdout.splitlines()[0]).read_text(encoding="utf-8"))

    stdout, run = run_frames("monobehaviour.crowd.update/v1")
    assert run["schema"] == 1 and run["metric"] == "player-loop-ns-per-frame"
    assert f"monobehaviour.crowd.update/v1 ({backend}" in stdout and "120 frames: median" in stdout and "(Update)" in stdout
    for trial in run["trials"]:
        frames = trial["data"]["frames"]
        phases = frames["phases"]
        update = phases.index("Update")
        assert frames["scope"] == "Update" and frames["warmupFrames"] == 30 and frames["setupFrames"] >= 2
        assert len(frames["frameTicks"]) == 120 and all(t > 0 for t in frames["frameTicks"])
        # The default simulated step equals the fixed step, so every frame runs one fixed update.
        assert frames["fixedSteps"] == [1] * 120, frames["fixedSteps"]
        assert all(frames["phaseTicks"][i * len(phases) + update] > 0 for i in range(120))
        assert len(frames["betweenFrameTicks"]) == 120 and all(t >= 0 for t in frames["betweenFrameTicks"])
    _, scene = run_frames("test/frames.scene")
    assert all(t["data"]["frames"]["simulatedDeltaTime"] == 0.25 for t in scene["trials"])
    _, invalid = run_frames("test/frames.invalid", success=False)
    assert "validation failed" in invalid["trials"][0]["error"]
    # Unity logs an exception from Update and keeps running. The case must fail rather than pass.
    _, thrown = run_frames("test/frames.throws", success=False)
    assert "An exception was logged during test/frames.throws" in thrown["trials"][0]["error"], thrown["trials"][0]["error"]


def check_operations(cli, player, output, backend):
    options = ["--player", str(player), "--headless", "--out", str(output)]
    catalog = subprocess.check_output(cli + ["list", *options], encoding="utf-8").splitlines()
    assert "objects.instantiate-async/v1\tcopies=1000,children=8\tWarm operation" in catalog, catalog

    def run_operations(case, *extra, success=True):
        run = subprocess.run(cli + ["run", *options, "--case", case, "--launches", "2", "--operations", "4", *extra],
                             encoding="utf-8", stdout=subprocess.PIPE)
        assert (run.returncode == 0) == success, (case, run.returncode, run.stdout)
        print(run.stdout, end="", flush=True)
        data = json.loads(Path(run.stdout.splitlines()[0]).read_text(encoding="utf-8"))
        operations = [dict(t["data"]["operations"], frequency=t["data"]["frequency"]) for t in data["trials"] if t["data"]]
        return run.stdout, operations, data

    stdout, launches, run = run_operations("objects.instantiate-async/v1")
    assert run["schema"] == 1 and run["metric"] == "async-ns-per-operation"
    assert f"objects.instantiate-async/v1 ({backend}" in stdout and "4 operations: median" in stdout and "(Warm)" in stdout
    assert all(o["completion"] == "callback" and len(o["ticks"]) == 4 and min(o["ticks"]) > 0 for o in launches)
    _, launches, _ = run_operations("test/op.scene")
    assert all(o["completion"] == "callback" and min(o["frames"]) >= 1 for o in launches), launches
    _, launches, _ = run_operations("test/op.routine")
    assert all(o["completion"] == "frame" and o["frames"] == [3] * 4 for o in launches), launches
    _, launches, _ = run_operations("test/op.awaitable")
    assert all(o["completion"] == "callback" and min(o["frames"]) >= 1 for o in launches), launches
    stdout, launches, _ = run_operations("test/op.task")
    assert "(First)" in stdout and all(t / o["frequency"] >= 0.020 for o in launches for t in o["ticks"]), launches
    task_run = stdout.splitlines()[0]
    assert "1 of 4 operations" in subprocess.check_output(cli + ["report", task_run, "--md"], encoding="utf-8")
    _, _, invalid = run_operations("test/op.invalid", success=False)
    assert "validation failed for test/op.invalid after operation 1" in invalid["trials"][0]["error"]
    _, _, thrown = run_operations("test/op.throws", success=False)
    assert "An exception was logged during test/op.throws" in thrown["trials"][0]["error"], thrown["trials"][0]["error"]


def check_entities(cli, player, output):
    case = "entities.crowd.move/v1"
    options = ["--player", str(player), "--headless", "--out", str(output)]
    catalog = subprocess.check_output(cli + ["list", *options], encoding="utf-8")
    assert case + "\tentities=10000,dt=0.25\t1 tick/invocation" in catalog.splitlines(), catalog
    run = subprocess.run(cli + ["run", *options, "--case", case, "--launches", "2", "--batches", "5"],
                         encoding="utf-8", stdout=subprocess.PIPE, check=True)
    print(run.stdout, end="", flush=True)
    data = json.loads(Path(run.stdout.splitlines()[0]).read_text(encoding="utf-8"))
    for trial in data["trials"]:
        assert trial["data"]["player"]["burst"] == "enabled"
        assert trial["data"]["cases"][0]["fixtureMode"] == "per-launch"
        ticks = 0
        for phase in ("pilot", "warmup", "confirmation", "measured"):
            for batch in trial["data"][phase]:
                ticks += batch["invocations"]
                assert batch["lastResult"] == f"ticks={ticks}"
    assert "(" + data["trials"][0]["data"]["player"]["backend"] + ", Burst enabled)" in run.stdout


def builtin_package(version, name):
    """Version of a package that ships with the editor, or None."""
    location = json.loads(subprocess.check_output(["unity", "editors", "path", version, "--json"], encoding="utf-8"))
    root = Path(location["data"]["path"])
    resources = (root / "Editor/Data/Resources" if platform.system() == "Windows" else
                 (root if root.suffix == ".app" else root / "Unity.app") / "Contents/Resources")
    packages = json.loads((resources / "PackageManager/Editor/manifest.json").read_text(encoding="utf-8"))["packages"]
    return packages.get(name, {}).get("version")


def check_lifetime(path, resets):
    log = (path.parent / "player-0001.log").read_text(encoding="utf-8")
    assert log.count("Creating test fixture") == log.count("Releasing test fixture") == 1
    assert f"Releasing test fixture after {resets} resets" in log


def check_steady(cli, player, output, backend, tool_version, burst, allocation_player=None):
    sample = "chunks.generate/v1"
    options = ["--player", str(player), "--headless", "--out", str(output)]
    catalog = subprocess.check_output(cli + ["list", *options], encoding="utf-8")
    assert sample + "\tcells=256,seed=17\t1 chunk/invocation" in catalog.splitlines()

    def run_case(case, *extra, success=True):
        run = subprocess.run(cli + ["run", *options, "--case", case, *extra],
                             encoding="utf-8", stdout=subprocess.PIPE)
        if (run.returncode == 0) != success:
            raise RuntimeError(f"Unexpected exit {run.returncode} for {case}: {run.stdout}")
        print(run.stdout, end="", flush=True)
        path = Path(run.stdout.splitlines()[0])
        return path, json.loads(path.read_text(encoding="utf-8"))

    path, run = run_case(sample)
    assert run["schema"] == 1 and run["metric"] == "steady-state-batch-ns-per-operation"
    assert run["tool"].startswith(tool_version)
    medians = []
    assert len(run["trials"]) == 5
    for trial in run["trials"]:
        data = trial["data"]
        assert trial["exitCode"] == 0 and data["player"]["backend"] == backend and data["player"]["burst"] == burst
        assert data["cases"][0]["id"] == sample and len(data["measured"]) == 20
        for phase in ("pilot", "warmup", "confirmation", "measured"):
            assert data[phase] and all(b["lastResult"] == "1935803248" for b in data[phase])
        medians.append(statistics.median(
            b["ticks"] * 1e9 / data["frequency"] / b["invocations"] for b in data["measured"]))
    replay = subprocess.check_output(cli + ["report", str(path)], encoding="utf-8")
    check_median(replay, medians, "/chunk")

    quick = ["--launches", "1", "--batches", "3", "--warmup-ms", "5"]
    reset_path, reset = run_case("test/reset", *quick, "--target-ms", "1000")
    data = reset["trials"][0]["data"]
    assert data["cases"][0]["fixtureMode"] == "per-batch"
    assert data["cases"][0]["operationsPerInvocation"] == 2
    assert all(int(b["lastResult"]) == b["invocations"] for b in data["measured"])
    reset_median = statistics.median(b["ticks"] * 1e9 / data["frequency"] / b["invocations"] / 2
                                     for b in data["measured"])
    check_median(subprocess.check_output(cli + ["report", str(reset_path)], encoding="utf-8"),
                 [reset_median], "/operation")
    _, slow = run_case("test/slow", *quick, "--target-ms", "1")
    data = slow["trials"][0]["data"]
    assert data["targetReached"] and data["invocations"] == 1
    _, allocating = run_case("test/allocations", *quick)
    assert all(b["lastResult"] == "4096" and b["gen0Collections"] >= 0
               for b in allocating["trials"][0]["data"]["measured"])
    # A 4096-byte array every 32 calls. CoreCLR counts it with the array header; other players cannot count.
    measured = allocating["trials"][0]["data"]["measured"]
    if allocating["trials"][0]["data"]["player"]["backend"] == "coreclr":
        per_call = sum(b["allocatedBytes"] for b in measured) / sum(b["invocations"] for b in measured)
        assert allocating["trials"][0]["data"]["allocationCounter"] == "thread" and 4096 / 32 <= per_call < 4200 / 32, per_call
    else:
        assert allocating["trials"][0]["data"]["allocationCounter"] == "unavailable"
        assert all(b["allocatedBytes"] == -1 for b in measured)
        # The allocation player counts them exactly: 4096 bytes and the array header per 32 calls.
        _, counted = run_case("test/allocations", *quick, "--allocation-player", str(allocation_player))
        launch = counted["allocations"]["launch"]["data"]
        assert launch["allocationCounter"] == "frame" and launch["player"]["development"], launch["player"]
        assert launch["player"]["scripts"] == "release", launch["player"]
        per_call = min(b["allocatedBytes"] / b["invocations"] for b in launch["measured"])
        assert 4096 / 32 < per_call < 4200 / 32, per_call
        _, tracked = run_case("test/tracked-memory", *quick, "--allocation-player", str(allocation_player), "--tracked-memory")
        samples = tracked["allocations"]["launch"]["data"]["trackedMemoryDeltaBytes"]
        # The workload retains 8 MiB once per batch. Allow for unrelated process-wide changes.
        assert 7 * 1024**2 <= statistics.median(samples) <= 9 * 1024**2, samples
    fixture_path, fixture_run = run_case("test/launch-fixture", "--launches", "1", "--batches", "3",
                                         "--target-ms", "5", "--warmup-ms", "900")
    data = fixture_run["trials"][0]["data"]
    assert data["cases"][0]["fixtureMode"] == "per-launch-with-reset"
    assert data["pilot"][-1]["ticks"] >= data["targetTicks"]
    assert sum(b["ticks"] for b in data["warmup"]) * 1000 >= 900 * data["frequency"]
    batches = [b for phase in ("pilot", "warmup", "confirmation", "measured") for b in data[phase]]
    assert all(int(b["lastResult"]) == b["invocations"] for b in batches)
    check_lifetime(fixture_path, len(batches) + len(data["harness"]))
    invalid_path, invalid = run_case("test/launch-fixture-invalid", *quick, success=False)
    assert "expected 0, observed 1" in invalid["trials"][0]["error"]
    check_lifetime(invalid_path, 0)
    failed_path, failed = run_case("test/invalid", *quick, success=False)
    assert "Result validation failed for test/invalid: expected 2, observed 1." in failed["trials"][0]["error"]
    assert subprocess.run(cli + ["report", str(failed_path)]).returncode != 0
    _, missing = run_case("test/missing", *quick, success=False)
    assert "Registered cases: " in missing["trials"][0]["error"] and sample in missing["trials"][0]["error"]


def check_generated(cli, player, project_options, output, backend):
    """Cases written by the source generator from [Benchmark] and [Params] attributes. Built and run
    with --allocations, which also builds the allocation player for Mono and IL2CPP."""
    catalog = subprocess.check_output(cli + ["list", "--player", str(player), "--out", str(output)], encoding="utf-8")
    ids = [f"GeneratedChecksum.{m}(Cells={c})" for c in (64, 256) for m in ("Scalar", "Unrolled")]
    assert all(f"{i}\tCells=" in catalog for i in ids), catalog
    run = subprocess.run(cli + ["run", *project_options, "--allocations", "--filter", "GeneratedChecksum.*", "--headless",
                                "--out", str(output), "--quick", "--target-ms", "2", "--warmup-ms", "50"],
                         capture_output=True, encoding="utf-8", timeout=2400)
    assert run.returncode == 0, (run.stdout, run.stderr)
    print(run.stdout, end="", flush=True)
    index = json.loads(Path(run.stdout.splitlines()[0]).read_text(encoding="utf-8"))
    assert sorted(index["cases"]) == sorted(ids), index["cases"]
    lines = [line for line in run.stdout.splitlines() if line.startswith("| ")]
    split = lambda line: [cell.strip() for cell in line.strip().strip("|").split(" | ")]
    rows = {row["Case"]: row for row in (dict(zip(split(lines[0]), split(line))) for line in lines[1:])}
    assert set(rows) == set(ids), run.stdout
    # Grouped and in numeric parameter order, baseline first.
    assert list(rows) == [f"GeneratedChecksum.{m}(Cells={c})" for c in (64, 256) for m in ("Scalar", "Unrolled")], list(rows)
    assert all(rows[i]["Ratio"] == "1.00" for i in ids if ".Scalar(" in i), rows
    assert not any("result differs" in row.get("Flags", "") for row in rows.values()), rows
    # Per byte through OperationsPerInvokeFrom. CoreCLR counts allocations in the timed player, Mono and
    # IL2CPP in the allocation player that --allocations builds. Neither method allocates.
    assert all(row["Median"].endswith("/byte") for row in rows.values()), rows
    assert all(row["Allocated"] == "0 B/byte" for row in rows.values()), rows


def check_suite(cli, player, output):
    cases = ["chunks.generate/v1", "monobehaviour.crowd.update/v1", "objects.instantiate-async/v1"]
    selection = ["--case", cases[0], "--filter", "monobehaviour.*", "--case", cases[2]]
    settings = ["--headless", "--out", str(output), "--target-ms", "1", "--warmup-ms", "1",
                "--batches", "3", "--frames", "12", "--warmup-frames", "2", "--operations", "3"]
    def call(*args, expected=0):
        result = subprocess.run([*cli, *map(str, args)], capture_output=True, encoding="utf-8", timeout=450)
        assert result.returncode == expected, (result.returncode, result.stdout, result.stderr)
        return result.stdout
    index = Path(call("run", "--player", player, *selection, *settings, "--launches", 1).splitlines()[0])
    assert json.loads(index.read_text(encoding="utf-8"))["cases"] == cases
    report = call("report", index, "--md")
    assert all(case in report for case in cases)
    historical = json.loads(call("compare", index, index, "--ci", "--json", expected=3))
    assert historical["verdict"] == "descriptive" and historical["gate"]["familySize"] == 3
    # Same player on both sides. The broad threshold checks interval/exit wiring on real players.
    result = json.loads(call("compare", "--baseline-player", player, "--candidate-player", player, *selection,
                             *settings, "--blocks", 5, "--confidence", "0.8", "--threshold-percent", 10000,
                             "--seed", 42, "--ci", "--json"))
    assert result["verdict"] == "no-regression" and result["gate"]["familySize"] == 3
    assert [c["caseId"] for c in result["cases"]] == cases
    for case in result["cases"]:
        comparison = case["comparison"]
        assert comparison["gate"] == result["gate"] and comparison["interval"]["lowerRank"] == 1
    replay = json.loads(call("compare", result["baseline"], result["candidate"], "--ci", "--json"))
    assert replay == result
    print(f"Suite run, three adjusted intervals and offline CI replay passed: {result['baseline']}", flush=True)


def main():
    # Redirected Windows logs use the system code page by default. Preserve the CLI's UTF-8 reports.
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__)
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--editor", type=Path, help="Path to a Unity CLI registered editor executable")
    selection.add_argument("--editor-version", help="Exact installed editor version (defaults to the project pin)")
    parser.add_argument("--backend", choices=["mono", "il2cpp", "coreclr"], required=True)
    parser.add_argument("--entities", nargs="?", const="builtin", metavar="VERSION",
                        help="Add com.unity.entities and the Entities Crowd sample. Defaults to the editor's built-in version.")
    args = parser.parse_args()
    windows = platform.system() == "Windows"
    if not windows and platform.system() != "Darwin":
        parser.error("Run this smoke test on Windows or macOS.")
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix=f"smoke-{args.backend}-", dir=artifacts))
    print(f"Build and player logs: {output}", flush=True)
    project = output / "SmokeProject"
    shutil.copytree(root / "validation/SmokeProject", project,
                    ignore=shutil.ignore_patterns("Library", "Temp", "Logs", "UserSettings"))
    package = output / "com.akeit0.unibench"
    shutil.copytree(root / "Packages/com.akeit0.unibench", package,
                    ignore=shutil.ignore_patterns("*.gen.csproj", "*.gen.csproj.meta"))
    shutil.copytree(package / "Samples~/ChunkGeneration", project / "Assets/ChunkGeneration")
    shutil.copytree(package / "Samples~/MonoBehaviourCrowd", project / "Assets/MonoBehaviourCrowd")
    shutil.copytree(package / "Samples~/AsyncInstantiate", project / "Assets/AsyncInstantiate")
    manifest = {"dependencies": {"com.akeit0.unibench": "file:../../com.akeit0.unibench"}}
    if args.entities == "builtin" and args.editor:
        parser.error("With --editor, pass an explicit --entities VERSION.")
    if args.entities:
        editor_version = args.editor_version or (root / "validation/SmokeProject/ProjectSettings/ProjectVersion.txt") \
            .read_text(encoding="utf-8").split()[1]
        entities = builtin_package(editor_version, "com.unity.entities") if args.entities == "builtin" else args.entities
        if not entities:
            parser.error(f"Unity {editor_version} has no built-in Entities package. Pass --entities VERSION.")
        manifest["dependencies"]["com.unity.entities"] = entities
        shutil.copytree(package / "Samples~/EntitiesCrowd", project / "Assets/EntitiesCrowd")
    (project / "Packages/manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    cli_project = root / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", str(cli_project), "-c", "Release"], check=True)
    cli = ["dotnet", str(cli_project / "bin/Release/net10.0/UniBench.Cli.dll")]
    options = ["--project", str(project), "--target", "win-x64" if windows else "macos-arm64", "--backend", args.backend]
    if args.editor:
        installs = json.loads(subprocess.check_output(["unity", "editors", "-i", "--json"], encoding="utf-8"))
        def matches_editor(location):
            path = Path(location)
            return args.editor.resolve() in (path.resolve(), (path / "Contents/MacOS/Unity").resolve())
        version = next(e["version"] for e in installs["data"]["items"] if matches_editor(e["location"]))
        options += ["--editor-version", version]
    elif args.editor_version:
        options += ["--editor-version", args.editor_version]

    def snapshot():
        return {p: hashlib.sha256(p.read_bytes()).digest() for source in (project, package)
                for p in source.rglob("*") if p.is_file()}
    before = snapshot()
    diagnosis = json.loads(subprocess.check_output(cli + ["doctor", *options], encoding="utf-8"))
    assert diagnosis["backends"][0]["status"] == "candidate"
    # Player settings apply to UniBench's private project copy only. The snapshot below checks the source.
    # Unity 7000 removed Low stripping, and CoreCLR players need a 7000 editor here. Minimal exists everywhere.
    stripping = "minimal" if args.backend == "coreclr" else "low"
    tuned = ["--stripping", stripping] + (["--il2cpp-codegen", "size"] if args.backend == "il2cpp" else []) + \
        (["--incremental-gc", "off"] if args.backend != "coreclr" else [])
    manifest_path = subprocess.check_output(cli + ["build", *options, *tuned, "--out", str(output), "--no-cache"], encoding="utf-8").strip()
    built = json.loads(Path(manifest_path).read_text(encoding="utf-8"))
    listing_log = Path(manifest_path).parent / "verification/player-0001.log"
    assert "Creating test fixture" not in listing_log.read_text(encoding="utf-8")
    assert built["status"] == "verified" and built["observedPlayer"]["backend"] == args.backend
    settings = built["observedPlayer"]["buildSettings"]
    assert settings == built["buildSettings"]
    for field in ("il2cppCompilerConfiguration", "il2cppCodeGeneration", "managedStrippingLevel", "incrementalGc"):
        assert settings[field] == built["buildSettings"][field] and settings[field] != "unrecorded", settings
    assert (settings["il2cppCompilerConfiguration"] == "not-applicable") == (args.backend != "il2cpp")
    assert settings["managedStrippingLevel"] == stripping.capitalize(), settings
    assert settings["il2cppCodeGeneration"] == ("OptimizeSize" if args.backend == "il2cpp" else "not-applicable"), settings
    assert settings["incrementalGc"] == ("not-applicable" if args.backend == "coreclr" else "disabled"), settings
    assert (settings["incrementalGc"] == "not-applicable") == (args.backend == "coreclr")
    assert built["buildGuid"] == built["observedPlayer"]["buildGuid"] and before == snapshot()
    tool_version = subprocess.check_output(cli + ["--version"], encoding="utf-8").strip()
    assert built["tool"] == tool_version and tool_version != "unknown"
    player = Path(built["player"])
    check_player(cli, built, output)
    engine_version = tuple(map(int, built["selectedEditor"].split(".")[:2]))
    burst = "enabled" if args.entities or engine_version >= (6000, 6) else "absent"
    assert settings["burstSafetyChecks"] in ({"enabled", "disabled"} if burst == "enabled" else {"not-applicable"}), settings
    allocation_player = None
    if args.backend != "coreclr":
        # A development player with release-compiled scripts, for the profiler's allocation counter.
        counting = json.loads(Path(subprocess.check_output(cli + ["build", *options, *tuned, "--allocations", "--out", str(output)],
                                                           encoding="utf-8").strip()).read_text(encoding="utf-8"))
        observed = counting["observedPlayer"]
        assert counting["allocations"] and counting["status"] == "verified" and observed["development"], observed
        assert observed["scripts"] == "release" and observed["buildSettings"] == settings, observed
        assert {"Assembly-CSharp.dll", "UniBench.Runtime.dll"} <= set(counting["releaseScripts"]), counting["releaseScripts"]
        allocation_player = Path(counting["player"])
    assert built["allocations"] is False and built["observedPlayer"]["scripts"] == "release"
    check_steady(cli, player, output, args.backend, tool_version, burst, allocation_player)
    check_frames(cli, player, output, args.backend)
    check_operations(cli, player, output, args.backend)
    check_suite(cli, player, output)
    # Build and run in one command, as a user iterating on benchmarks would.
    project_options = [o for i, o in enumerate(options) if o != "--target" and (i == 0 or options[i - 1] != "--target")]
    check_generated(cli, player, project_options, output, args.backend)
    if args.entities:
        check_entities(cli, player, output)


if __name__ == "__main__":
    main()
