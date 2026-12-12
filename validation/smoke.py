"""Build a disposable Unity project and check the installed host/player combination."""

from archive import SCHEMA, read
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
        return run.stdout, read(Path(run.stdout.splitlines()[0]))

    stdout, run = run_frames("monobehaviour.crowd.update/v1")
    assert run["type"] == "steady-state-run" and run["schema"] == SCHEMA and run["metric"] == "player-loop-ns-per-frame"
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
    _, faulted = run_frames("test/frames.task-fault", success=False)
    assert "Frame setup task failed" in faulted["trials"][0]["error"]
    _, final_log = run_frames("test/frames.final-log", success=False)
    assert "Logged during final frame validation" in final_log["trials"][0]["error"]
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
    assert "objects.instantiate-async/v2\tcopies=1000,children=8\tWarm operation" in catalog, catalog

    def run_operations(case, *extra, success=True, count=4):
        run = subprocess.run(cli + ["run", *options, "--case", case, "--launches", "2", "--operations", str(count), *extra],
                             encoding="utf-8", stdout=subprocess.PIPE)
        assert (run.returncode == 0) == success, (case, run.returncode, run.stdout)
        print(run.stdout, end="", flush=True)
        data = read(Path(run.stdout.splitlines()[0]))
        operations = [dict(t["data"]["operations"], frequency=t["data"]["frequency"]) for t in data["trials"] if t["data"]]
        return run.stdout, operations, data

    stdout, launches, run = run_operations("objects.instantiate-async/v2")
    assert run["type"] == "steady-state-run" and run["schema"] == SCHEMA and run["metric"] == "async-ns-per-operation"
    assert f"objects.instantiate-async/v2 ({backend}" in stdout and "4 operations: median" in stdout and "(Warm)" in stdout
    assert all(o["completion"] == "callback" and len(o["ticks"]) == 4 and min(o["ticks"]) > 0 for o in launches)
    _, launches, _ = run_operations("test/op.scene")
    assert all(o["completion"] == "callback" and o["loadingPriority"] == "Low" and min(o["frames"]) >= 1 for o in launches), launches
    _, launches, _ = run_operations("test/op.routine")
    assert all(o["completion"] == "frame" and o["frames"] == [3] * 4 for o in launches), launches
    _, launches, _ = run_operations("test/op.awaitable")
    assert all(o["completion"] == "callback" and min(o["frames"]) >= 1 for o in launches), launches
    stdout, launches, _ = run_operations("test/op.task")
    assert "(First)" in stdout and all(t / o["frequency"] >= 0.020 for o in launches for t in o["ticks"]), launches
    task_run = stdout.splitlines()[0]
    assert "1 of 4 operations" in subprocess.check_output(cli + ["report", task_run, "--format", "md"], encoding="utf-8")
    _, _, canceled = run_operations("test/op.cleanup-canceled", success=False)
    assert "cancel" in canceled["trials"][0]["error"].lower(), canceled
    _, _, final_log = run_operations("test/op.final-log", success=False, count=1)
    assert "Logged during final operation cleanup" in final_log["trials"][0]["error"]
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
    data = read(Path(run.stdout.splitlines()[0]))
    assert len(data["trials"]) == 2
    for trial in data["trials"]:
        assert trial["exitCode"] == 0 and not trial["error"], trial["error"]
        assert trial["data"]["player"]["burst"] == "enabled"
        assert trial["data"]["cases"][0]["fixtureMode"] == "per-launch"
        assert len(trial["data"]["measured"]) == 5
        ticks = 0
        for phase in ("pilot", "warmup", "confirmation", "measured"):
            for batch in trial["data"][phase]:
                ticks += batch["invocations"]
                assert batch["invocations"] > 0 and batch["resultType"] == "System.Int64", batch
                assert batch["lastResult"] == str(ticks), (phase, ticks, batch)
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
    assert sample + "\tcells=256,seed=System.UInt32:17\t1 chunk/invocation" in catalog.splitlines()

    def run_case(case, *extra, success=True):
        run = subprocess.run(cli + ["run", *options, "--case", case, *extra],
                             encoding="utf-8", stdout=subprocess.PIPE)
        if (run.returncode == 0) != success:
            raise RuntimeError(f"Unexpected exit {run.returncode} for {case}: {run.stdout}")
        print(run.stdout, end="", flush=True)
        path = Path(run.stdout.splitlines()[0])
        return path, read(path)

    path, run = run_case(sample)
    assert run["type"] == "steady-state-run" and run["schema"] == SCHEMA and run["metric"] == "steady-state-batch-ns-per-operation"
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


def check_groups(cli, player, source, output):
    """Grouped batch cases registered from C#. With --release, built
    and run from the project with --allocations, which also builds the allocation player for Mono and IL2CPP.
    Otherwise run on the players built above, which have the same settings."""
    catalog = subprocess.check_output(cli + ["list", "--player", str(player), "--out", str(output)], encoding="utf-8")
    ids = [f"Checksum.{m}(Cells={c})" for c in (64, 256) for m in ("Scalar", "Unrolled")]
    assert all(f"{i}\tCells=" in catalog for i in ids), catalog
    # Value text in case IDs is the same on every runtime.
    assert ("test/format\tf=System.Single:3eaaaaab,d=System.Double:3fd5555555555555,big=System.Double:412e848000000000,flag=System.Boolean:true,tiny=System.Double:3ee4f8b588e368f1,"
            "tie=System.Single:472929d0,maxF=System.Single:7f7fffff,maxD=System.Double:7fefffffffffffff\t") in catalog, catalog
    run = subprocess.run(cli + ["run", *source, "--filter", "Checksum.*", "--headless",
                                "--out", str(output), "--short", "--target-ms", "2", "--warmup-ms", "50"],
                         capture_output=True, encoding="utf-8", timeout=2400)
    assert run.returncode == 0, (run.stdout, run.stderr)
    print(run.stdout, end="", flush=True)
    index = read(Path(run.stdout.splitlines()[0]))
    assert sorted(index["cases"]) == sorted(ids), index["cases"]
    lines = [line for line in run.stdout.splitlines() if line.startswith("| ")]
    split = lambda line: [cell.strip() for cell in line.strip().strip("|").split(" | ")]
    rows = {row["Case"]: row for row in (dict(zip(split(lines[0]), split(line))) for line in lines[1:])}
    assert set(rows) == set(ids), run.stdout
    # Grouped and in numeric parameter order, baseline first.
    assert list(rows) == [f"Checksum.{m}(Cells={c})" for c in (64, 256) for m in ("Scalar", "Unrolled")], list(rows)
    assert all(rows[i]["Ratio"] == "1.00" for i in ids if ".Scalar(" in i), rows
    assert not any("result differs" in row.get("Flags", "") for row in rows.values()), rows
    # Per byte through operationsPerInvoke. CoreCLR counts allocations in the timed player, Mono and
    # IL2CPP in the allocation player that --allocations builds. Neither method allocates.
    assert all(row["Median"].endswith("/byte") for row in rows.values()), rows
    assert all(row["Allocated"] == "0 B/byte" for row in rows.values()), rows


def check_suite(cli, player, output, live_comparison):
    cases = ["chunks.generate/v1", "monobehaviour.crowd.update/v1", "objects.instantiate-async/v2"]
    selection = ["--case", cases[0], "--filter", "monobehaviour.*", "--case", cases[2]]
    settings = ["--headless", "--out", str(output), "--target-ms", "1", "--warmup-ms", "1",
                "--batches", "4", "--frames", "12", "--warmup-frames", "2", "--operations", "3"]
    def call(*args, expected=0):
        result = subprocess.run([*cli, *map(str, args)], capture_output=True, encoding="utf-8", timeout=450)
        assert result.returncode == expected, (result.returncode, result.stdout, result.stderr)
        return result.stdout
    index = Path(call("run", "--player", player, *selection, *settings, "--launches", 1).splitlines()[0])
    assert read(index)["cases"] == cases
    report = call("report", index, "--format", "md")
    assert all(case in report for case in cases)
    historical = json.loads(call("compare", index, index, "--ci", "--format", "json", expected=3))
    assert historical["verdict"] == "descriptive" and historical["gate"]["familySize"] == 3
    if not live_comparison:
        print(f"Suite run and offline replay passed. Live paired comparison runs with --release: {index}", flush=True)
        return
    # Same player on both sides. The broad threshold checks interval/exit wiring on real players.
    result = json.loads(call("compare", "--baseline-player", player, "--candidate-player", player, *selection,
                             *settings, "--blocks", 7, "--confidence", "0.8", "--threshold-percent", 10000,
                             "--seed", 42, "--ci", "--format", "json"))
    assert result["verdict"] == "no-regression" and result["gate"]["familySize"] == 3
    assert [c["caseId"] for c in result["cases"]] == cases
    for case in result["cases"]:
        comparison = case["comparison"]
        assert comparison["gate"] == result["gate"] and comparison["interval"]["lowerRank"] == 1
    replay = json.loads(call("compare", result["baseline"], result["candidate"], "--ci", "--format", "json"))
    assert replay == result
    print(f"Suite run, three adjusted intervals and offline CI replay passed: {result['baseline']}", flush=True)


def check_editor(cli, project, built, output):
    """run --in-editor measures batch cases in a batch-mode Editor on the project itself, without a copy or build.
    The lane's work project is disposable, so it takes UNIBENCH into its Player settings for the Editor."""
    script = project / "Assets/Editor/SmokeDefine.cs"
    script.parent.mkdir(parents=True, exist_ok=True)
    script.write_text("""using UnityEditor; using UnityEditor.Build;
public static class SmokeDefine { public static void Apply() { PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Standalone, "UNIBENCH"); AssetDatabase.SaveAssets(); } }
""", encoding="utf-8")
    setup = subprocess.run([built["editorPath"], "-batchmode", "-nographics", "-quit", "-projectPath", str(project),
                            "-executeMethod", "SmokeDefine.Apply", "-logFile", str(output / "editor-setup.log")], timeout=1800)
    assert setup.returncode == 0, setup
    editor = ["--project", str(project), "--in-editor", "--editor-version", built["selectedEditor"], "--out", str(output)]
    run = subprocess.run(cli + ["run", *editor, "--filter", "Checksum.*", "--short"], capture_output=True, encoding="utf-8", timeout=1800)
    assert run.returncode == 0, (run.stdout, run.stderr)
    print(run.stdout, end="", flush=True)
    lines = [line for line in run.stdout.splitlines() if line.startswith("| ")]
    split = lambda line: [cell.strip() for cell in line.strip().strip("|").split(" | ")]
    rows = {row["Case"]: row for row in (dict(zip(split(lines[0]), split(line))) for line in lines[1:])}
    assert sorted(rows) == sorted(f"Checksum.{m}(Cells={c})" for c in (64, 256) for m in ("Scalar", "Unrolled")), rows
    assert all("[Unity Editor]" in row["Flags"] and row["Ratio"] for row in rows.values()), rows
    assert "Player: editor" in run.stdout and "Build GUID: editor" in run.stdout, run.stdout
    suite = Path(run.stdout.splitlines()[0])
    saved = read((suite.parent / "case-0001/run.json"))
    exported = json.loads(subprocess.check_output(cli + ["report", str(suite), "--format", "unity"], encoding="utf-8"))
    assert saved["trials"][0]["data"]["player"]["buildSettings"]["managedCodeVariant"] == "not-applicable"
    assert exported["Player"]["BuildTarget"] == saved["editorBuildTarget"] == ("StandaloneWindows64" if platform.system() == "Windows" else "StandaloneOSX")
    frames = subprocess.run(cli + ["run", *editor, "--case", "test/frames.scene"], capture_output=True, encoding="utf-8", timeout=1800)
    assert frames.returncode == 1 and "run in players" in frames.stderr, (frames.stdout, frames.stderr)
    print("Editor run of grouped cases passed; frame cases are refused.", flush=True)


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
    parser.add_argument("--release", action="store_true",
                        help="Checks for a compatibility row before a release: build the first player with --no-cache in a "
                             "fresh project path, and run a live paired suite comparison on real players. By default the "
                             "project sits at a stable path per lane, so the Library cache stays warm, and the paired "
                             "statistics are left to the fixture checks in steady.py and compare.py.")
    args = parser.parse_args()
    windows = platform.system() == "Windows"
    if not windows and platform.system() != "Darwin":
        parser.error("Run this smoke test on Windows or macOS.")
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix=f"smoke-{args.backend}-", dir=artifacts))
    print(f"Build and player logs: {output}", flush=True)
    # The build cache is keyed by the absolute project path. A stable path per lane lets repeated runs reuse
    # Unity's imported Library. Each run still copies fresh sources, so edits and deletions reach the player.
    if args.release:
        work = output
    else:
        lane = "-".join(str(part) for part in (args.editor_version or (args.editor and args.editor.stem) or "pinned",
                                                args.backend, args.entities and f"entities{args.entities}") if part)
        work = artifacts / "smoke-work" / lane
        shutil.rmtree(work, ignore_errors=True)
        work.mkdir(parents=True)
    project = work / "SmokeProject"
    shutil.copytree(root / "validation/SmokeProject", project,
                    ignore=shutil.ignore_patterns("Library", "Temp", "Logs", "UserSettings"))
    package = work / "com.akeit0.unibench"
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
    cache = ["--no-cache"] if args.release else []
    manifest_path = subprocess.check_output(cli + ["build", *options, *tuned, "--out", str(output), *cache], encoding="utf-8").strip()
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
    assert settings["managedCodeVariant"] == ("Release" if engine_version >= (6000, 6) else "not-applicable"), settings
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
        assert {"Assembly-CSharp.dll", "UniBench.Runtime.dll"} <= set(counting["workloadScripts"]), counting["workloadScripts"]
        allocation_player = Path(counting["player"])
    assert built["allocations"] is False and built["observedPlayer"]["scripts"] == "release"
    check_steady(cli, player, output, args.backend, tool_version, burst, allocation_player)
    check_frames(cli, player, output, args.backend)
    check_operations(cli, player, output, args.backend)
    check_suite(cli, player, output, live_comparison=args.release)
    if args.release:
        # Build and run in one command, as a user iterating on benchmarks would. The same player settings as
        # the builds above, so Unity's incremental build reuses their IL2CPP output.
        source = [o for i, o in enumerate(options) if o != "--target" and (i == 0 or options[i - 1] != "--target")] + \
            tuned + ["--allocations"]
    else:
        source = ["--player", str(player)] + (["--allocation-player", str(allocation_player)] if allocation_player else [])
    check_groups(cli, player, source, output)
    if args.entities:
        check_entities(cli, player, output)
    check_editor(cli, project, built, output)


if __name__ == "__main__":
    main()
