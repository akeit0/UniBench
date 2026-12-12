"""Exercise steady-state collection, failure handling and live paired comparison with a fake player."""

from archive import SCHEMA, read, write
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import plistlib
import shutil
import statistics
import subprocess
import tempfile

from startup import build_tools, invoke

CASE = "fixture/work"
FRAMES = "fixture/frames"
LOADS = "fixture/load"


def md_table(report):
    """The Markdown table as one dict per row, keyed by column header."""
    lines = [line for line in report.splitlines() if line.startswith("| ")]
    split = lambda line: [cell.strip() for cell in line.strip().strip("|").split(" | ")]
    headers = split(lines[0])
    return [dict(zip(headers, split(line))) for line in lines[1:]]


def check_codegen(cli, output):
    """codegen finds a method's definition in a build's IL2CPP output, not its declarations or other methods."""
    build = output / "codegen"
    cpp = build / "player/Game_BackUpThisFolder_ButDontShipItWithYourGame/il2cppOutput"
    cpp.mkdir(parents=True)
    (build / "player/Game.exe").write_bytes(b"")
    name = "SumCode_ForLoop_m" + "D0" * 20
    lambda_name = "U3CU3Ec_U3CConfigureU3Eb__0_0_m" + "AB" * 20
    (cpp / "Game.cpp").write_text("\n".join([
        f"IL2CPP_EXTERN_C IL2CPP_METHOD_ATTR int64_t {name} (void* ___0_values, const RuntimeMethod* method) ;",
        f"IL2CPP_EXTERN_C IL2CPP_METHOD_ATTR int64_t {name} (void* ___0_values, const RuntimeMethod* method) ",
        "{", "\treturn 1;", "}",
        "IL2CPP_EXTERN_C IL2CPP_METHOD_ATTR int64_t SumCode_ForLoopFast_m" + "EE" * 20 + " (const RuntimeMethod* method) ",
        "{", "\treturn 2;", "}",
        f"IL2CPP_EXTERN_C IL2CPP_METHOD_ATTR int32_t {lambda_name} (void* __this, const RuntimeMethod* method) ",
        "{", "\treturn 3;", "}", ""]))
    manifest = build / "build.json"
    write(manifest, {"type": "player-build", "schema": SCHEMA, "backend": "il2cpp", "buildGuid": "11111111111111111111111111111111", "playerRelativePath": "player/Game.exe"})
    boot = build / "player/Game_Data/boot.config"
    boot.parent.mkdir()
    boot.write_text("build-guid=" + "2" * 32)
    assert "differs from observed player GUID" in invoke(cli, "codegen", manifest, "SumCode.ForLoop", "--cpp", code=1).stderr
    boot.write_text("build-guid=" + "1" * 32)
    assert "no generated C++ hashes" in invoke(cli, "codegen", manifest, "SumCode.ForLoop", "--cpp", code=1).stderr
    source = cpp / "Game.cpp"
    hashes = {source.name: hashlib.sha256(source.read_bytes()).hexdigest()}
    write(manifest, dict(read(manifest), cppSourceHashes=hashes))
    printed = invoke(cli, "codegen", manifest, "SumCode.ForLoop", "--cpp").stdout
    assert printed.count("## ") == 1 and f"## {name}" in printed and "return 1;" in printed and "Game.cpp:2" in printed, printed
    assert "return 2;" in invoke(cli, "codegen", manifest, "SumCode.ForLoop*", "--cpp").stdout
    assert "return 3;" in invoke(cli, "codegen", manifest, "<>c.<Configure>b__0_0", "--cpp").stdout
    assert "matches Missing.Method" in invoke(cli, "codegen", manifest, "Missing.Method", "--cpp", code=1).stderr
    if platform.system() == "Darwin":
        check_macos_disassembly(cli, build, name)
    backup = cpp.parent.rename(build / "player/Other_BackUpThisFolder_ButDontShipItWithYourGame")
    (backup / "il2cppOutput/Game.cpp").write_text(source.name + " from another build")
    mismatch = invoke(cli, "codegen", manifest, "SumCode.ForLoop", "--cpp", code=1)
    assert not mismatch.stdout and "differs from the build manifest" in mismatch.stderr
    write(manifest, dict(read(manifest), backend="mono"))
    assert "codegen reads IL2CPP builds" in invoke(cli, "codegen", manifest, "SumCode.ForLoop", code=1).stderr


def check_macos_disassembly(cli, build, name):
    # A stripped arm64 dylib plus its dSYM, in the same layout as Unity's IL2CPP player.
    # The app only serves as codegen input. No Unity installation is needed.
    app = build / "player/Game.app"
    inner = app / "Contents/MacOS/Game"
    inner.parent.mkdir(parents=True)
    inner.touch()
    (app / "Contents/Info.plist").write_bytes(plistlib.dumps({"CFBundleExecutable": "Game"}))
    data = app / "Contents/Resources/Data"
    data.mkdir(parents=True)
    shutil.copyfile(build / "player/Game_Data/boot.config", data / "boot.config")
    binary = app / "Contents/Frameworks/GameAssembly.dylib"
    binary.parent.mkdir()
    symbols = build / "player/Game_BackUpThisFolder_ButDontShipItWithYourGame/GameAssembly.dSYM"
    source = build / "loop.c"
    obj = build / "loop.o"
    source.write_text(f'__attribute__((visibility("hidden"), used)) void {name}(volatile int *p, unsigned n) '
                      '{ do { *p += 1; } while (--n); }')

    def link():
        subprocess.run(["xcrun", "clang", "-arch", "arm64", "-g", "-O1", "-c", source, "-o", obj], check=True)
        subprocess.run(["xcrun", "clang", "-arch", "arm64", "-dynamiclib", obj, "-o", binary], check=True)

    link()
    subprocess.run(["xcrun", "dsymutil", binary, "-o", symbols], check=True)
    subprocess.run(["xcrun", "strip", "-x", binary], check=True)
    manifest = build / "mac-build.json"
    write(manifest, dict(read(build / "build.json"), playerRelativePath="player/Game.app"))
    asm = invoke(cli, "codegen", manifest, "SumCode.ForLoop*", "--asm").stdout
    assert "arm64: GameAssembly.dylib at " in asm and "Loop 0x" in asm and "ret" in asm and "C++:" not in asm, asm
    assert "no standalone instruction range" in asm, asm  # ForLoopFast exists only in the C++ fixture.
    combined = invoke(cli, "codegen", app, "SumCode.ForLoop").stdout
    assert "Game.cpp:2" in combined and "arm64: GameAssembly.dylib" in combined, combined
    source.write_text(source.read_text().replace("+= 1", "+= 2"))
    link()
    assert "matching arm64 UUIDs" in invoke(cli, "codegen", inner, "SumCode.ForLoop", "--asm", code=1).stderr
    fallback = invoke(cli, "codegen", app, "SumCode.ForLoop")
    assert "Game.cpp:2" in fallback.stdout and "matching arm64 UUIDs" in fallback.stderr


def check_group_report(cli, output, run):
    """Runs edited into one group: Slow costs twice as much and returns another result. Two parameter
    values check ratios per parameter and the BenchmarkDotNet-like row order."""
    def member(name, baseline, scale, result, cells, build=None, native=None):
        edited = json.loads(json.dumps(run))
        case = f"group.{name}(Cells={cells})"
        edited["caseId"] = case
        for trial in edited["trials"]:
            data = trial["data"]
            if build:
                data["player"]["buildGuid"] = build
            data["cases"][0].update(id=case, group="group", baseline=baseline, parameters=f"Cells={cells}")
            if native:
                data["cases"][0]["nativeCode"] = native
            for batch in data["pilot"] + data["warmup"] + data["confirmation"] + data["measured"]:
                batch["lastResult"] = result
            for batch in data["measured"]:
                batch["ticks"] *= scale
        path = output / f"group-{name}-{cells}{'-' + build if build else ''}{'-native' if native else ''}.json"
        write(path, edited)
        return path
    files = [member("Slow", False, 2, "43", 256), member("Base", True, 1, "42", 256),
             member("Slow", False, 2, "43", 64), member("Base", True, 1, "42", 64)]
    report = invoke(cli, "report", *files, "--format", "md").stdout
    rows = md_table(report)
    assert [r["Case"] for r in rows] == ["group.Base(Cells=64)", "group.Slow(Cells=64)",
                                         "group.Base(Cells=256)", "group.Slow(Cells=256)"], report
    assert [r["Ratio"] for r in rows] == ["1.00", "2.00", "1.00", "2.00"], report
    assert all(("[result differs from baseline]" in r.get("Flags", "")) == (".Slow" in r["Case"]) for r in rows), report
    # The fixture allocates 24 bytes per invocation of one operation.
    assert all(r["Allocated"] == "24 B/operation" for r in rows) and "Allocated:" in report, report
    assert "Ratio    :" in report
    other = output / "different-work.json"
    for field, value in [("inputId", "alternate/v1"), ("unit", "byte"), ("operationsPerInvocation", 100), ("fixtureMode", "per-batch")]:
        alternate = read(files[0])
        for trial in alternate["trials"]:
            trial["data"]["cases"][0][field] = value
        write(other, alternate)
        row = md_table(invoke(cli, "report", files[1], other, "--format", "md").stdout)[1]
        assert not row["Ratio"] and "workload definition differs" in row["Flags"], row
    for field, value in [("profilerEnabled", True), ("jobWorkers", 3)]:
        alternate = read(files[0])
        for trial in alternate["trials"]:
            trial["data"][field] = value
        write(other, alternate)
        row = md_table(invoke(cli, "report", files[1], other, "--format", "md").stdout)[1]
        assert not row["Ratio"] and "profiler or job worker" in row["Flags"]
    alternate = read(files[0])
    data = alternate["trials"][0]["data"]
    data["warmup"] = data["warmup"][:1]
    data["warmup"][0]["ticks"] = 1
    write(other, alternate)
    assert "inconsistent" in invoke(cli, "compare", files[1], other, "--ci", code=1).stderr
    data["unstable"] = True
    write(other, alternate)
    assert "warmup unstable" in invoke(cli, "report", other).stdout
    build = "f931f3ce7ede4e4ea803b77e57ec8f08"
    second = [member("Base", True, 4, "44", 64, build), member("Slow", False, 8, "44", 64, build)]
    rows = md_table(invoke(cli, "report", files[3], *second, "--format", "md").stdout)
    assert sorted(float(r["Ratio"]) for r in rows) == [1, 1, 2]
    assert all("result differs" not in r.get("Flags", "") for r in rows)
    # Two matching baseline runs give no unique denominator.
    rows = md_table(invoke(cli, "report", *second, second[0], "--format", "md").stdout)
    assert all(not r.get("Ratio") for r in rows)
    # Exports for other tools give one entry per run, in nanoseconds per unit, and refuse what would merge.
    github = json.loads(invoke(cli, "report", *files, "--format", "github").stdout)
    times = {e["name"]: e for e in github if not e["name"].endswith(" allocated")}
    assert set(times) == {"group.Base(Cells=64)", "group.Slow(Cells=64)", "group.Base(Cells=256)", "group.Slow(Cells=256)"}, github
    assert all(e["unit"] == "ns/operation" and e["value"] > 0 for e in times.values()), github
    assert math.isclose(times["group.Slow(Cells=64)"]["value"], 2 * times["group.Base(Cells=64)"]["value"], rel_tol=1e-9), github
    assert {e["name"]: e["value"] for e in github if e["name"].endswith(" allocated")} == \
        {name + " allocated": 24 for name in times}, github
    unity = json.loads(invoke(cli, "report", *files, "--format", "unity").stdout)
    assert {"TestSuite", "Date", "Player", "Hardware", "Editor", "Dependencies", "Results"} <= set(unity), unity.keys()
    result = next(r for r in unity["Results"] if r["Name"] == "group.Slow(Cells=64)")
    assert result["ClassName"] == "group" and result["MethodName"] == "Slow", result
    time, allocated = result["SampleGroups"]
    # SampleUnit.Nanosecond is 0 and Byte is 4 in Unity's enum, which JsonUtility writes as a number.
    assert time["Unit"] == 0 and len(time["Samples"]) == run["launches"] and time["Median"] == times["group.Slow(Cells=64)"]["value"], time
    assert allocated["Unit"] == 4 and allocated["Samples"] == [24] * run["launches"], allocated
    assert "appears in several runs" in invoke(cli, "report", files[0], files[0], "--format", "github", code=1).stderr
    assert "differ in Build GUID" in invoke(cli, "report", files[3], second[1], "--format", "unity", code=1).stderr
    invoke(cli, "report", *files, "--format", "csv", code=1)
    # Separately built IL2CPP players differ in code layout, which pairing cannot balance. Comparisons say so.
    def il2cpp(name, guid):
        edited = json.loads(json.dumps(run))
        for trial in edited["trials"]:
            trial["data"]["player"].update(backend="il2cpp", buildGuid=guid)
            trial["data"]["player"]["buildSettings"].update(il2cppCompilerConfiguration="Release", il2cppCodeGeneration="OptimizeSpeed")
        path = output / f"layout-{name}.json"
        write(path, edited)
        return path
    # A run --in-editor run reports the Editor and compares only with Editor runs.
    editor = json.loads(json.dumps(run))
    for trial in editor["trials"]:
        trial["data"]["player"].update(platform="WindowsEditor", buildGuid="editor")
        trial["data"]["player"]["buildSettings"]["managedStrippingLevel"] = "not-applicable"
        trial["data"]["player"]["buildSettings"]["managedCodeVariant"] = "not-applicable"
    editor_file = output / "editor-run.json"
    write(editor_file, editor)
    report = invoke(cli, "report", editor_file, "--format", "md").stdout
    assert "Player: editor" in report and "[Unity Editor]" in report and "[development player]" not in report, report
    plain = output / "plain-run.json"
    write(plain, run)
    verdict = json.loads(invoke(cli, "compare", plain, editor_file, "--format", "json", code=1).stdout)
    assert verdict["verdict"] == "incompatible" and "platform" in {d["dimension"] for d in verdict["differences"]}, verdict
    a, b = il2cpp("a", "a" * 32), il2cpp("b", "b" * 32)
    assert "built separately" in invoke(cli, "compare", a, b, "--format", "md").stdout
    assert "built separately" in invoke(cli, "compare", a, b).stdout
    assert "built separately" not in invoke(cli, "compare", a, il2cpp("a2", "a" * 32), "--format", "md").stdout
    # IL2CPP can fold implementations with identical machine code into one function. Cases of a group that
    # run the same function are flagged; a different function, or an unknown one, is not.
    folded = [member("Base", True, 1, "42", 32, native="il2cpp:+4096"), member("Slow", False, 1, "42", 32, native="il2cpp:+4096"),
              member("Other", False, 1, "42", 32, native="il2cpp:-64")]
    rows = {r["Case"]: r.get("Flags", "") for r in md_table(invoke(cli, "report", *folded, "--format", "md").stdout)}
    assert "[same native code as group.Slow(Cells=32)]" in rows["group.Base(Cells=32)"], rows
    assert "[same native code as group.Base(Cells=32)]" in rows["group.Slow(Cells=32)"], rows
    assert "same native code" not in rows["group.Other(Cells=32)"], rows
    assert all("same native code" not in r.get("Flags", "") for r in md_table(invoke(cli, "report", *files, "--format", "md").stdout))
    # Two runs of one case are not two implementations.
    assert all("same native code" not in r.get("Flags", "") for r in md_table(invoke(cli, "report", folded[2], folded[2], "--format", "md").stdout))
    malformed = read(folded[0])
    malformed["trials"][0]["data"]["cases"][0]["nativeCode"] = "0x1234"
    write(folded[0], malformed)
    invoke(cli, "report", folded[0], code=1)
    # A run from an older or later format, is rejected with the formats this CLI reads.
    original = json.dumps(read(files[1]))
    older = json.loads(original)
    older["schema"] -= 1
    write(files[1], older)
    assert "predates the supported format" in invoke(cli, "report", files[1], code=1).stderr
    older["schema"] += 2
    write(files[1], older)
    assert "written by a later UniBench" in invoke(cli, "report", files[1], code=1).stderr
    # A batch archive has one payload; corrupt counters and unrelated payloads cannot be replayed.
    write(files[1], json.loads(original))
    trial_path = Path(str(files[1]) + ".trials") / "00000001.json"
    trial_path.write_text(trial_path.read_text().replace('"ticks":', '"ticks": 0, "ticks":', 1))
    assert "duplicate" in invoke(cli, "report", files[1], code=1).stderr.lower()
    for corrupt in ("protocol", "jobWorkers", "gen0Collections", "allocatedBytes", "frames", "operations"):
        broken = json.loads(original)
        data = broken["trials"][0]["data"]
        assert "frames" not in data and "operations" not in data
        if corrupt == "protocol":
            data[corrupt] -= 1
        elif corrupt == "jobWorkers":
            data[corrupt] = -1
        elif corrupt in ("frames", "operations"):
            data[corrupt] = {}
        else:
            data["measured"][0][corrupt] = -2
        write(files[1], broken)
        invoke(cli, "report", files[1], code=1)
    for field, value in (("extra", 1), ("ticks", "10")):
        broken = json.loads(original)
        broken["trials"][0]["data"]["measured"][0][field] = value
        write(files[1], broken)
        invoke(cli, "report", files[1], code=1)
    untyped = json.loads(original)
    del untyped["type"]
    write(files[1], untyped)
    invoke(cli, "report", files[1], code=1)
    write(files[1], json.loads(original))
    missing = read(files[0])
    del missing["trials"][0]["data"]["cases"][0]["group"]
    write(files[0], missing)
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
    records = Path(str(path) + ".trials")
    assert len(list(records.glob("*.json"))) == 3 and len(list(records.glob("*.context"))) == 1
    assert "trials" not in json.loads(path.read_bytes()) and not list(path.parent.glob("*.result"))
    collector = run["collector"]
    assert collector["version"] == version and collector["worktree"] in ("clean", "dirty", "unknown")
    assert len(collector["moduleId"]) == 36 and (not collector["commit"] or collector["commit"] in version)
    assert all(len(t["data"]["measured"]) == 4 and t["exitCode"] == 0 for t in run["trials"])
    expected = f"{CASE} (mono), 3 launches × 4 batches: median 1.000 µs/operation (launch medians 1.000–1.000 µs), allocated 24 B/operation"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    settings = "Settings: mono release player, C# optimizations on, managed code variant Release, stripping Disabled, incremental GC enabled"
    assert settings in result.stdout.splitlines() and settings in invoke(cli, "report", path).stdout, result.stdout
    assert "[development player]" not in result.stdout
    # Player settings options configure the build that --project makes, so a prebuilt player rejects them.
    assert "--project" in invoke(cli, "run", "--player", fixture, "--case", CASE, "--stripping", "high", code=1).stderr
    assert "takes debug, release, master" in invoke(cli, "run", "--player", fixture, "--case", CASE, "--il2cpp-config", "fast", code=1).stderr
    assert "apply to --backend il2cpp" in invoke(cli, "build", "--project", output, "--target", "win-x64", "--backend", "mono",
                                                  "--il2cpp-config", "master", code=1).stderr
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-no-allocations")
    assert "allocated" not in result.stdout, result.stdout
    # --short runs one launch of five batches, and explicit options still apply.
    _, _, quick = run_case(cli, fixture, output, "--short")
    assert quick["launches"] == 1 and quick["profile"]["measuredBatches"] == 5 and quick["profile"]["warmupBatches"] == 6
    _, _, quick = run_case(cli, fixture, output, "--batches", 7, "--short")
    assert quick["launches"] == 1 and quick["profile"]["measuredBatches"] == 7
    result, _, timed = run_case(cli, fixture, output, "--measurement-ms", 26, "--target-ms", 5, "--warmup-ms", 2500, "--short")
    assert timed["profile"]["measuredBatches"] == 6 and timed["profile"]["targetMs"] == 5 and timed["profile"]["warmupMs"] == 2500
    assert "Timed work: warmup" in result.stdout and "measurement 6 batches" in result.stdout
    assert "Choose" in invoke(cli, "run", "--measurement-ms", 100, "--batches", 3, code=1).stderr
    assert "10000 batches" in invoke(cli, "run", "--target-ms", 1, "--measurement-ms", 10001, code=1).stderr
    invoke(cli, "run", "--player", fixture, "--project", output, "--case", CASE, code=1)
    invoke(cli, "run", "--player", fixture, "--backend", "mono", "--case", CASE, code=1)
    # A build manifest stands in for the player it names.
    manifest = output / "build-fixture" / "build.json"
    manifest.parent.mkdir(exist_ok=True)
    write(manifest, {"type": "player-build", "schema": SCHEMA, "buildGuid": "11111111111111111111111111111111", "playerRelativePath": os.path.relpath(fixture, manifest.parent)})
    _, _, built = run_case(cli, manifest, output, "--launches", 1, "--batches", 3)
    assert Path(built["executable"]) == Path(fixture).resolve(), built["executable"]

    write(manifest, dict(read(manifest), buildGuid="22222222222222222222222222222222"))
    _, _, mismatch = run_case(cli, manifest, output, "--short", code=1)
    assert "differs from observed player GUID" in mismatch["trials"][0]["error"]

    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-gc")
    assert "[6 gen0 collections in 3/3 batches]" in result.stdout, result.stdout
    assert "gen0" not in invoke(cli, "report", path).stdout
    assert "empty harness is" not in result.stdout
    check_group_report(cli, output, run)
    check_codegen(cli, output)
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-harness")
    assert "[empty harness is 50% of the measurement]" in result.stdout, result.stdout
    assert "Empty harness / measured median 50.0%, measured minus empty medians" in result.stdout
    assert "state may carry" not in result.stdout
    result, _, _ = run_case(cli, fixture, output, "--launches", 1, "--batches", 3, scenario="steady-stateful")
    assert "[result varies between batches; state may carry between invocations]" in result.stdout, result.stdout
    # A cooldown is recorded and becomes a comparison condition.
    result, cooled, cooled_run = run_case(cli, fixture, output, "--launches", 2, "--batches", 3, "--cooldown-ms", 50)
    assert cooled_run["cooldownMs"] == 50
    _, plain, _ = run_case(cli, fixture, output, "--launches", 2, "--batches", 3)
    difference = json.loads(invoke(cli, "compare", plain, cooled, "--format", "json", code=1).stdout)
    assert difference["verdict"] == "incompatible", difference
    assert dict(dimension="cooldownMs", baseline="0", candidate="50", disposition="incompatible") in difference["differences"]

    for scenario, case, message in [
        ("steady-bad-token", CASE, "launch token"),
        ("steady-error", CASE, "Fixture workload failed."),
        ("steady-inconsistent", CASE, "inconsistent steady-state measurements"),
        ("steady-old-protocol", CASE, "The player uses UniBench steady-state protocol 11, but this CLI"),
        (None, "fixture/missing", "Unknown benchmark case: fixture/missing"),
    ]:
        result, path, run = run_case(cli, fixture, output, "--launches", 2, code=1, scenario=scenario, case=case)
        trial, = run["trials"]
        assert message in trial["error"] and message in result.stderr, (scenario, result.stderr)
        if scenario == "steady-bad-token":
            assert trial["data"] is None, trial
        replay = invoke(cli, "report", path, code=1)
        assert "Incomplete steady-state launch 1: " in replay.stderr and message in replay.stderr, replay.stderr

    # A setting that batch cases ignore must not make their runs incompatible.
    _, plain, _ = run_case(cli, fixture, output, "--launches", 1)
    _, framed, _ = run_case(cli, fixture, output, "--launches", 1, "--frames", 100)
    unused = json.loads(invoke(cli, "compare", plain, framed, "--format", "json").stdout)
    assert unused["verdict"] == "descriptive" and not unused["differences"], unused

    # The fixture lifetime is part of the measurement, so a different one blocks a verdict.
    conditions = unused["baseline"]["conditions"]
    assert conditions["fixtureMode"] == "none" and "batchBudgetClock" not in conditions, conditions
    changed = read(plain)
    changed["trials"][0]["data"]["cases"][0]["fixtureMode"] = "per-launch"
    modified = output / "launch-fixture.json"
    write(modified, changed)
    incompatible = json.loads(invoke(cli, "compare", plain, modified, "--ci", "--format", "json", code=1).stdout)
    assert incompatible["verdict"] == "incompatible"
    assert {d["dimension"] for d in incompatible["differences"]} == {"fixtureMode"}

    # Missing declarations are compatible only when both sides omit the same field.
    annotated = output / "declared.json"
    source = read(plain)
    meta = source["trials"][0]["data"]["cases"][0]
    meta.update(inputId="bytes/v1", validationRule="rule:within-1pct/v1")
    write(annotated, source)
    for name in ["inputId", "validationRule"]:
        for different in ["different/v2", None]:
            original = meta.pop(name)
            if different is not None:
                meta[name] = "rule:" + different if name == "validationRule" else different
            write(modified, source)
            meta[name] = original
            verdict = json.loads(invoke(cli, "compare", annotated, modified, "--format", "json", code=1).stdout)
            assert verdict["verdict"] == "incompatible" and [d["dimension"] for d in verdict["differences"]] == [name]
    assert json.loads(invoke(cli, "compare", annotated, annotated, "--format", "json").stdout)["baseline"]["conditions"]["inputId"] == "bytes/v1"
    mixed = read(annotated)
    mixed["trials"].append(json.loads(json.dumps(mixed["trials"][0])))
    mixed["trials"][1]["index"] = mixed["launches"] = 2
    mixed["trials"][1]["data"]["cases"][0]["inputId"] = "bytes/v2"
    write(modified, mixed)
    invoke(cli, "compare", annotated, modified, "--format", "json", code=1)

    # BenchmarkDotNet-style Markdown: one table for several runs, then a legend for units.
    table = invoke(cli, "report", plain, framed, "--format", "md").stdout
    rows = [line for line in table.splitlines() if line.startswith(f"| {CASE}")]
    assert len(rows) == 2 and "1.000 µs/operation" in rows[0], table
    assert "| Case " in table and "-:|" in table and "1 µs" in table and "Host OS:" in table, table
    for case, scope_runs in [(LOADS, "4 of 5 operations")]:
        _, loads, _ = run_case(cli, fixture, output, "--launches", 1, "--operations", 5, case=case)
        assert scope_runs in invoke(cli, "report", loads, "--format", "md").stdout
    report_md = invoke(cli, "compare", plain, framed, "--format", "md").stdout
    assert f"| {CASE} " in report_md and "descriptive" in report_md and "1.000 µs/operation" in report_md, report_md
    assert "Repeated option" in invoke(cli, "compare", plain, framed, "--format", "md", "--format", "json", code=1).stderr
    assert "accepts md or json" in invoke(cli, "compare", plain, framed, "--format", "csv", code=1).stderr

    result, partial, run = run_case(cli, fixture, output, "--launches", 1, "--timeout-seconds", 2, code=1, scenario="timeout")
    assert "Timed out after 2 seconds. Check that the Player includes UniBench" in run["trials"][0]["error"]
    # A report over several files names the one that cannot be summarized.
    for extra in [[], ["--format", "md"]]:
        failed = invoke(cli, "report", plain, partial, *extra, code=1)
        assert str(partial) in failed.stderr and "Incomplete" in failed.stderr, failed.stderr
    not_run = output / "not-a-run.json"
    not_run.write_text("{}", encoding="utf-8")
    assert "Not a UniBench run file" in invoke(cli, "report", not_run, code=1).stderr
    print("Passed steady-state collection, failure and replay checks.", flush=True)


def check_frames(cli, fixture, output):
    quick = ["--launches", 2, "--frames", 50, "--warmup-frames", 0]
    result, path, run = run_case(cli, fixture, output, *quick, case=FRAMES)
    assert run["type"] == "steady-state-run" and run["schema"] == SCHEMA and run["metric"] == "player-loop-ns-per-frame"
    comparison = json.loads(invoke(cli, "compare", path, path, "--format", "json").stdout)
    assert comparison["metric"] == run["metric"] and comparison["unit"] == "ns/frame" and not comparison["differences"]
    inconsistent = output / "wrong-metric.json"
    write(inconsistent, dict(run, metric="async-ns-per-operation"))
    for args in [("report", inconsistent), ("report", inconsistent, "--format", "md"), ("compare", path, inconsistent)]:
        assert "metric does not match" in invoke(cli, *args, code=1).stderr
    write(inconsistent, dict(run, schema=run["schema"] + 1))
    assert "written by a later UniBench" in invoke(cli, "compare", path, inconsistent, code=1).stderr
    archived = read(path)
    for trial in archived["trials"]:
        trial["data"]["frames"]["phases"][:2] = ["Initialization", "TimeUpdate"]
    write(inconsistent, archived)
    mismatch = json.loads(invoke(cli, "compare", path, inconsistent, "--format", "json", code=1).stdout)
    assert [d["dimension"] for d in mismatch["differences"]] == ["framePhases"]
    for trial in archived["trials"]:
        data = trial["data"]
        data["cases"][0]["scope"] = data["frames"]["scope"] = data["frames"]["phases"][0] = "Frame"
    write(inconsistent, archived)
    assert json.loads(invoke(cli, "report", inconsistent, "--format", "github").stdout)[0]["value"] == 1750
    expected = f"{FRAMES} (mono), 2 launches × 50 frames: median 1.000 µs/frame (Update)"
    assert expected in result.stdout and expected in invoke(cli, "report", path).stdout, result.stdout
    assert "phase medians: TimeUpdate 100.000 ns, Initialization 100.000 ns" in result.stdout and "Update 1.000 µs" in result.stdout
    assert "p95 1.000 µs, max 1.000 µs, 2 setup frames, 20.000 ms simulated/frame, 50 fixed steps" in result.stdout, result.stdout
    # Fifty distinct Update durations (50 down to 1 µs) exercise type 7 interpolation
    # between ranks, unlike the flat sample above or a nearest-rank percentile.
    ramp = read(path)
    for trial in ramp["trials"]:
        frames = trial["data"]["frames"]
        phase = frames["phases"].index("Update")
        for i in range(50):
            index = i * len(frames["phases"]) + phase
            extra = frames["phaseTicks"][index] * (49 - i)
            frames["phaseTicks"][index] += extra
            frames["frameTicks"][i] += extra
    ramp_path = output / "frame-quantiles.json"
    write(ramp_path, ramp)
    assert "25.500 µs/frame (Update), p95 47.550 µs, max 50.000 µs" in invoke(cli, "report", ramp_path).stdout
    data = run["trials"][0]["data"]["frames"]
    assert len(data["frameTicks"]) == 50 and len(data["phaseTicks"]) == 50 * len(data["phases"])
    assert "between frames (excluded): median 20.000 ns" in result.stdout and "excluded, median]" not in result.stdout, result.stdout
    # Every frame needs its between-frame time.
    broken_path = output / "broken-frame.json"
    broken = json.loads(json.dumps(run))
    broken["trials"][0]["data"]["frames"]["betweenFrameTicks"] = [1]
    write(broken_path, broken)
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
    rows = md_table(invoke(cli, "report", path, "--format", "md").stdout)
    assert rows[0]["Allocated"] == "32 B/operation", rows
    groups = json.loads(invoke(cli, "report", path, "--format", "unity").stdout)["Results"][0]["SampleGroups"]
    assert groups[1]["Samples"] == [32], groups
    assert "Unity tracked memory delta" not in rows[0]
    tracked, tracked_path, tracked_run = run_case(cli, fixture, output, *extra, "--tracked-memory")
    samples = tracked_run["allocations"]["launch"]["data"]["trackedMemoryDeltaBytes"]
    assert all(not trial["data"]["trackedMemoryDeltaBytes"] for trial in tracked_run["trials"])
    assert len(samples) == len(tracked_run["allocations"]["launch"]["data"]["measured"])
    delta = f"{statistics.median(samples):g} B/batch"
    assert min(samples) < 0 < max(samples) and delta in tracked.stdout
    assert md_table(invoke(cli, "report", tracked_path, "--format", "md").stdout)[0]["Unity tracked memory delta"] == delta
    # The timed launches come from the release player.
    assert "Player: release" in invoke(cli, "report", path, "--format", "md").stdout
    # The allocation player must be one, and must match the measured player.
    result = invoke(cli, "run", "--player", fixture, "--case", CASE, "--out", output, *extra[:4],
                    "--allocation-player", fixture, code=1)
    assert "did not run in an allocation player" in result.stderr, result.stderr
    edited = read(path)
    edited["allocations"]["launch"]["data"]["player"]["cpu"] = "other"
    tampered = output / "allocations-tampered.json"
    write(tampered, edited)
    assert "allocation player differs" in invoke(cli, "report", tampered, code=1).stderr
    edited = read(path)
    edited["allocations"]["launch"]["data"]["player"]["buildSettings"]["managedCodeVariant"] = "Checked"
    write(tampered, edited)
    assert "managedCodeVariant" in invoke(cli, "report", tampered, code=1).stderr
    edited = read(path)
    del edited["allocations"]["launch"]["data"]["player"]["provenance"]
    write(tampered, edited)
    assert "provenance" in invoke(cli, "report", tampered, code=1).stderr
    edited = read(path)
    stamp = dict(benchmarkCommit="abc", benchmarkWorktree="dirty", benchmarkChanges="sha256:" + "a" * 64,
                 builderVersion="", builderCommit="", builderWorktree="", builderModuleId="release-builder", stagedInputs="sha256:" + "c" * 64, packageSources="")
    for trial in edited["trials"]:
        trial["data"]["player"]["provenance"] = stamp
    allocation_stamp = dict(stamp, builderModuleId="allocation-builder")
    edited["allocations"]["launch"]["data"]["player"]["provenance"] = allocation_stamp
    write(tampered, edited)
    assert "32 B/operation" in invoke(cli, "report", tampered).stdout
    allocation_stamp["benchmarkChanges"] = "sha256:" + "b" * 64
    write(tampered, edited)
    assert "source provenance" in invoke(cli, "report", tampered, code=1).stderr
    for provenance in (stamp, allocation_stamp):
        provenance.update(stagedInputs="", benchmarkChanges="")
    write(tampered, edited)
    assert "source provenance" in invoke(cli, "report", tampered, code=1).stderr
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


def check_plan(cli, players, output, baseline, candidate, expected_cases):
    if len(expected_cases) == 1 and expected_cases[0] is not None:
        stamped = []
        for name, source in (("baseline", baseline), ("candidate", candidate)):
            run = read(Path(source))
            for trial in run["trials"]:
                trial["data"]["player"]["provenance"] = dict(benchmarkCommit=name + "-commit", benchmarkWorktree="clean",
                    builderVersion="", builderCommit="", builderWorktree="", builderModuleId="", benchmarkChanges="", stagedInputs="", packageSources="")
            path = output / (name + "-clean.json")
            write(path, run)
            stamped.append(path)
        auto = json.loads(invoke(cli, "plan", *stamped).stdout)
        assert [auto["baselineRevision"], auto["candidateRevision"]] == ["baseline-commit", "candidate-commit"]
    revisions = ["--baseline-revision", "fixture-base", "--candidate-revision", "fixture-head"]
    text = invoke(cli, "plan", baseline, candidate, *revisions).stdout
    plan = json.loads(text)
    assert [c["id"] for c in plan["cases"]] == expected_cases and str(output) not in text
    assert plan["baselineRevision"] == "fixture-base" and plan["candidateRevision"] == "fixture-head"
    path = output / "portable-plan.json"
    path.write_text(text, encoding="utf-8")
    args = ["--baseline-player", players[0], "--candidate-player", players[1], "--out", output, "--format", "json"]
    assert "With --plan" in invoke(cli, "compare", "--plan", path, *args, "--seed", 17, code=1).stderr
    if plan["settings"]["profile"] is None:  # This startup plan fixes two blocks.
        rejected = output / "rejected-plan"
        result = json.loads(invoke(cli, "compare", "--plan", path, "--ci", "--baseline-player", players[0],
                                   "--candidate-player", players[1], "--out", rejected, "--format", "json", code=3).stdout)
        assert result["verdict"] == "insufficient" and result["measuredLaunches"] == 0 and not rejected.exists()
    result = json.loads(invoke(cli, "compare", "--plan", path, *args).stdout)
    if plan["settings"]["profile"] is not None:
        assert result["verdict"] == "regression"
    paths = [result[x] if plan["suite"] else result[x]["path"] for x in ("baseline", "candidate")]
    assert Path(paths[0]) != Path(baseline)
    assert read(Path(paths[0]).parents[1] / "experiment.json") == plan
    assert json.loads(invoke(cli, "plan", *paths).stdout) == plan
    assert "source revision" in invoke(cli, "plan", *paths, "--baseline-revision", "other", code=1).stderr
    if not plan["suite"]:
        assert read(Path(paths[0]))["pairing"]["experiment"] != read(Path(baseline))["pairing"]["experiment"]
        if plan["settings"]["profile"] is None:
            plan["cases"][0]["candidate"]["build"]["buildGuid"] = "different"
            mismatch = "build.buildGuid"
        else:
            plan["cases"][0]["candidate"]["work"]["inputId"] = "different"
            mismatch = "work.inputId"
        write(path, plan)
        failed = invoke(cli, "compare", "--plan", path, *args, code=1)
        assert mismatch in failed.stderr and json.loads(failed.stdout)["verdict"] == "incomplete"
        failure = read(Path(json.loads(failed.stdout)["candidate"]["path"]))
        assert mismatch in failure["trials"][0]["error"]
        assert "complete randomized pairs" in invoke(cli, "plan", paths[0], json.loads(failed.stdout)["candidate"]["path"], code=1).stderr
    plan["cases"][0]["order"] = "X" * plan["settings"]["blocks"]
    write(path, plan)
    assert "block schedule" in invoke(cli, "compare", "--plan", path, *args, code=1).stderr
    plan["settings"]["blokcs"] = 6
    write(path, plan)
    assert "blokcs" in invoke(cli, "compare", "--plan", path, *args, code=1).stderr


def check_case_pair(cli, fixture, output):
    env = {**os.environ, "UNIBENCH_FIXTURE_SCENARIO": "case-pair"}
    alternate = "fixture/alternative"
    args = ["compare", "--player", fixture, "--baseline-case", CASE, "--candidate-case"]
    settings = ["--blocks", 8, "--seed", 5, "--batches", 4, "--out", output, "--format", "json"]
    assert "distinct" in invoke(cli, *args, CASE, *settings, env=env, code=1).stderr
    assert "differs" in invoke(cli, *args, "fixture/other-input", *settings, env=env, code=1).stderr
    assert "inputId" in invoke(cli, *args, FRAMES, *settings, code=1).stderr
    result = json.loads(invoke(cli, *args, alternate, *settings, env=env).stdout)
    few = json.loads(invoke(cli, *args, alternate, "--blocks", 8, "--batches", 1, "--ci", "--out", output,
                            "--format", "json", env=env, code=3).stdout)
    assert few["verdict"] == "inconclusive" and "at least 4" in few["reason"]
    assert "at least 4" in invoke(cli, "compare", few["baseline"]["path"], few["candidate"]["path"], "--ci", code=3).stdout
    bindings = {"baseline": CASE, "candidate": alternate}
    assert result["cases"] == bindings and result["verdict"] == "regression" and result["effectRatio"] == 2
    paths = [Path(result[arm]["path"]) for arm in bindings]
    a, b = map(read, paths)
    order = a["pairing"]["order"]
    assert sorted(order) == list("AAAABBBB") and a["pairing"]["cases"] == b["pairing"]["cases"] == bindings
    for i, first in enumerate(order):
        first_run, second_run = (a, b) if first == "A" else (b, a)
        assert [r["trials"][i]["sequence"] for r in (first_run, second_run)] == [2 * i + 1, 2 * i + 2]
    assert json.loads(invoke(cli, "compare", *paths, "--format", "json").stdout) == result
    markdown = invoke(cli, "compare", *paths, "--format", "md").stdout
    assert f"{CASE} → {alternate}" in markdown
    assert all(label in markdown for label in ("CPU affinity:", "Job workers:", "Unity:", "Backend:"))
    plan = json.loads(invoke(cli, "plan", *paths).stdout)
    assert plan["type"] == "experiment-plan" and plan["schema"] == SCHEMA and plan["cases"][0]["candidateId"] == alternate
    plan_path = output / "case-pair-plan.json"
    write(plan_path, plan)
    repeat = json.loads(invoke(cli, "compare", "--plan", plan_path, "--player", fixture,
                               "--out", output, "--format", "json", env=env).stdout)
    assert repeat["experiment"] != result["experiment"] and repeat["effectRatio"] == 2
    assert json.loads(invoke(cli, "plan", repeat["baseline"]["path"], repeat["candidate"]["path"]).stdout) == plan

    forecast = json.loads(invoke(cli, "pilot", *paths, "--detect-percent", 10, "--out", output, "--format", "json").stdout)
    assert forecast["cases"][0]["cases"] == bindings and read(Path(forecast["planPath"]))["cases"][0]["candidateId"] == alternate
    edited = output / "case-pair-edited.json"
    copied = read(paths[1])
    copied["profile"]["warmupFrames"] += 1
    write(edited, copied)
    assert "warmupFrames" not in plan["settings"]["profile"]
    assert json.loads(invoke(cli, "plan", paths[0], edited).stdout) == plan
    copied["trials"][0]["data"]["measured"][0]["lastResult"] = "wrong"
    write(edited, copied)
    assert "equality rule" in invoke(cli, "compare", paths[0], edited, "--ci", code=1).stderr
    for reused in (a["trials"][0], b["trials"][1]):
        copied = read(paths[1])
        copied["trials"][0]["data"]["token"] = reused["data"]["token"]
        write(edited, copied)
        assert "Duplicate launch token" in invoke(cli, "compare", paths[0], edited, code=1).stderr
    for trial in b["trials"]:
        trial["data"]["player"]["buildGuid"] = "2" * 32
    write(edited, b)
    assert json.loads(invoke(cli, "compare", paths[0], edited, "--format", "json", code=1).stdout)["verdict"] == "incompatible"
    b = read(paths[1])
    for trial in b["trials"]:
        trial["data"]["cases"][0]["validationRule"] = "rule:other"
    write(edited, b)
    assert json.loads(invoke(cli, "compare", paths[0], edited, "--format", "json", code=1).stdout)["verdict"] == "incompatible"
    b["pairing"]["cases"]["candidate"] = "other-case"
    write(edited, b)
    assert "case ID" in invoke(cli, "compare", paths[0], edited, code=1).stderr


def check_paired(cli, fixture, output):
    # A copy with a 10% higher synthetic cost is a known regression with identical recorded conditions.
    slower = output / "slower"
    shutil.copytree(fixture.parent, slower)
    (slower / "cost.txt").write_text("1100", encoding="utf-8")
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", CASE, "--blocks", 8, "--seed", 7, "--measurement-ms", 31, "--out", output,
                    "--ci", "--format", "json", code=2, timeout=180)
    live = json.loads(result.stdout)
    assert live["verdict"] == "regression" and math.isclose(live["effectRatio"], 1.1), live
    assert live["interval"]["lowerRank"] == 1 and not live["differences"]
    root = Path(live["baseline"]["path"]).parents[1]
    assert read(root / "comparison.json") == live
    baseline, candidate = (read(root / arm / "run.json") for arm in ("baseline", "candidate"))
    assert baseline["profile"]["measuredBatches"] == candidate["profile"]["measuredBatches"] == 4
    order = baseline["pairing"]["order"]
    assert sorted(order) == list("AAAABBBB") and candidate["pairing"]["order"] == order
    for i, arm in enumerate(order):
        first, second = (baseline, candidate) if arm == "A" else (candidate, baseline)
        assert first["trials"][i]["sequence"] == 2 * i + 1 and second["trials"][i]["sequence"] == 2 * i + 2
    replay = invoke(cli, "compare", live["baseline"]["path"], live["candidate"]["path"], "--ci", "--format", "json", code=2)
    assert json.loads(replay.stdout) == live
    table = invoke(cli, "compare", live["baseline"]["path"], live["candidate"]["path"], "--ci", "--format", "md", code=2).stdout
    row = next(line for line in table.splitlines() if line.startswith(f"| {CASE} "))
    assert "1.000 µs/operation" in row and "1.100 µs/operation" in row and "1.1000×" in row and "+10.00%" in row, table
    assert "| regression" in row and "Interval coverage" in table, table

    # The same gate applies to the Update phase of a frame case.
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", FRAMES, "--blocks", 7, "--seed", 11, "--frames", 30, "--warmup-frames", 0,
                    "--out", output, "--ci", "--format", "json", code=2, timeout=180)
    frames = json.loads(result.stdout)
    assert frames["verdict"] == "regression" and math.isclose(frames["effectRatio"], 1.1) and frames["unit"] == "ns/frame"
    result = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", slower / fixture.name,
                    "--case", LOADS, "--blocks", 7, "--seed", 13, "--operations", 3, "--out", output,
                    "--ci", "--format", "json", code=2, timeout=180)
    loads = json.loads(result.stdout)
    assert frames["metric"] == "player-loop-ns-per-frame" and loads["metric"] == "async-ns-per-operation"
    assert loads["verdict"] == "regression" and math.isclose(loads["effectRatio"], 1.1) and loads["unit"] == "ns/operation"
    print("Passed live paired collection, schedule and replay checks.", flush=True)

    arms = ["--baseline-player", fixture, "--candidate-player", slower / fixture.name, "--out", output,
            "--seed", 7, "--frames", 12, "--operations", 3, "--batches", 4, "--ci", "--format", "json"]
    selection = ["--filter", "fixture/*", "--case", CASE]
    assert "smaller than" in invoke(cli, "compare", *arms, *selection, "--family-size", 2, code=1).stderr
    assert "matched no cases" in invoke(cli, "run", "--player", fixture, "--out", output, "--filter", "missing*", code=1).stderr
    repeated = invoke(cli, "run", "--player", fixture, "--case", CASE, "--case", CASE, "--launches", 1, "--out", output)
    assert read(Path(repeated.stdout.splitlines()[0]))["cases"] == [CASE]
    # A known lower bound needs no player, even with a wildcard.
    preflight = output / "preflight"
    for selection_args in (["--case", CASE], ["--all"], ["--startup"]):
        short = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", fixture,
                       *selection_args, "--blocks", 6, "--ci", "--format", "json", "--out", preflight, code=3)
        skipped = json.loads(short.stdout)
        assert skipped["verdict"] == "insufficient" and skipped["minimumBlocks"] == 7
        assert skipped["measuredLaunches"] == 0 and not preflight.exists()
    # One baseline catalog reveals the actual family size. Skip all measured launches.
    short = invoke(cli, "compare", "--baseline-player", fixture, "--candidate-player", fixture, "--all",
                   "--blocks", 8, "--ci", "--format", "json", "--out", preflight, code=3)
    skipped = json.loads(short.stdout)
    assert skipped["minimumBlocks"] == 9 and skipped["gate"]["familySize"] == 3
    assert not list(preflight.rglob("case-0001"))
    assert not list(preflight.glob("compare-*/candidate")) and not list(preflight.rglob("suite.json"))
    family = json.loads(invoke(cli, "compare", *arms, *selection, "--blocks", 9, code=2).stdout)
    assert family["gate"]["familySize"] == 3 and family["verdict"] == "regression"
    assert [c["caseId"] for c in family["cases"]] == sorted([CASE, LOADS, FRAMES])
    assert all(c["comparison"]["interval"]["lower"] > 1.05 for c in family["cases"])
    indexes = [family["baseline"], family["candidate"]]
    check_plan(cli, (fixture, slower / fixture.name), output, *indexes, sorted([CASE, LOADS, FRAMES]))
    check_plan(cli, (fixture, slower / fixture.name), output, live["baseline"]["path"], live["candidate"]["path"], [CASE])
    startup = json.loads(invoke(cli, "compare", "--startup", "--baseline-player", fixture, "--candidate-player", fixture,
                                "--out", output, "--blocks", 2, "--seed", 11, "--format", "json").stdout)
    check_plan(cli, (fixture, fixture), output, startup["baseline"]["path"], startup["candidate"]["path"], [None])
    assert json.loads(invoke(cli, "compare", *indexes, "--ci", "--format", "json", code=2).stdout) == family
    md = invoke(cli, "compare", *indexes, "--ci", "--format", "md", code=2).stdout
    assert "family size 3" in md and all(f"| {case} " in md for case in [CASE, LOADS, FRAMES])
    assert md.count("Observed changes across 9 pairs") == len(family["cases"])
    md = invoke(cli, "compare", *indexes, "--ci", "--timeline", "--format", "md", code=2).stdout
    assert md.count("Paired launch order") == len(family["cases"])
    assert "recorded" in invoke(cli, "compare", *indexes, "--family-size", 4, code=1).stderr
    arm = Path(indexes[1])
    original = read(arm)
    write(arm, dict(original, cases=original["cases"][:-1]))
    assert "case sets differ" in invoke(cli, "compare", *indexes, code=1).stderr
    write(arm, original)
    (arm.parent / "case-0001/run.json").unlink()
    missing = json.loads(invoke(cli, "compare", *indexes, "--ci", "--format", "json", code=1).stdout)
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
    resumed = json.loads(invoke(cli, "compare", *(a for a in arms if a != "--ci"), "--all", "--blocks", 2, env=failure, code=1).stdout)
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
    for option in (["--allocation-player", fixture], ["--tracked-memory"]):
        rejected = invoke(cli, "run", "--in-editor", "--project", output, "--all", *option, code=1)
        assert str(option[0]) in rejected.stderr, rejected.stderr
    version = invoke(cli, "--version").stdout.strip()
    check_collection(cli, fixture, output, version)
    check_frames(cli, fixture, output)
    check_operations(cli, fixture, output)
    check_allocations(cli, fixture, output)
    check_case_pair(cli, fixture, output)
    check_paired(cli, fixture, output)


if __name__ == "__main__":
    main()
