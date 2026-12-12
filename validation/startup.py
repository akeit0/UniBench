"""Exercise the startup protocol and optionally validate native players from build manifests."""

from archive import read, write
import argparse
import math
import os
from pathlib import Path
import platform
import re
import statistics
import subprocess
import tempfile


UNITS = [(1.0, "ns"), (1e3, "µs"), (1e6, "ms"), (1e9, "s")]


def time_unit(*nanoseconds):
    """Mirror of the CLI's display rule: the largest unit in which the smallest positive value is at least 1."""
    positive = [v for v in nanoseconds if v > 0]
    smallest = min(positive) if positive else 0
    return [u for u in UNITS if u[0] == 1 or smallest >= u[0]][-1]


def check_median(report, observations_ns, per=""):
    median = statistics.median(observations_ns)
    scale, suffix = time_unit(median, *observations_ns)
    match = re.search(r": median (\d+\.\d{3}) " + re.escape(suffix + per) + r"(?=\s|$)", report)
    assert match, report
    # Type 7 interpolation and averaging can round differently at the last displayed digit.
    expected = median / scale
    assert abs(float(match[1]) - expected) <= 0.0005 + 4 * math.ulp(expected), report


def invoke(cli, *args, code=0, env=None, timeout=90):
    result = subprocess.run([*cli, *map(str, args)], capture_output=True, encoding="utf-8",
                            errors="replace", env=env, timeout=timeout)
    if result.returncode != code:
        raise RuntimeError(f"Expected exit {code}, got {result.returncode}\n{result.stdout}\n{result.stderr}")
    return result


def check_player(cli, build, output):
    invoke(cli, "startup", build["player"], "--launches", 2, "--timeout-seconds", 60, "--headless", "--out", output,
           timeout=140)
    path, = output.glob("startup-*/run.json")
    run = read(path)
    assert run["metric"] == "process-launch-to-after-scene-load-receipt"
    assert run["headless"] and run["frequency"] > 0 and len(run["trials"]) == run["launches"] == 2
    for i, trial in enumerate(run["trials"], 1):
        player = trial["player"]
        assert trial["index"] == i and trial["exitCode"] == 0 and trial["error"] is None and trial["ticks"] > 0
        assert player["backend"] == build["backend"] and player["buildGuid"] == build["buildGuid"]
        assert player["unity"] == build["selectedEditor"] and not player["development"]
        assert player["provenance"] == build["provenance"]
        assert player["provenance"]["builderModuleId"] == build["builder"]["moduleId"]
        assert player.get("buildSettings") == build["observedPlayer"].get("buildSettings")
    milliseconds = [t["ticks"] * 1000 / run["frequency"] for t in run["trials"]]
    report = invoke(cli, "report", path).stdout
    nanoseconds = [m * 1e6 for m in milliseconds]
    check_median(report, nanoseconds)
    print(f'{build["backend"]}: two fresh launches and offline median verified. {path}', flush=True)


def check_protocol(cli, fixture, output):
    for scenario, count, deadline, error in [
        ("early-exit", 3, 10, "exited before completing the handshake"),
        ("timeout", 1, 2, "Timed out"),
        ("bad-token", 1, 10, "token mismatch"),
        ("failed-shutdown", 1, 10, "exited with code 18"),
    ]:
        directory = output / scenario
        result = invoke(cli, "startup", fixture, "--launches", count, "--timeout-seconds", deadline, "--out", directory,
                        env={**os.environ, "UNIBENCH_FIXTURE_SCENARIO": scenario}, code=1, timeout=30)
        path, = directory.glob("startup-*/run.json")
        run = read(path)
        failed = run["trials"][-1]
        assert run["launches"] == count and error in failed["error"] and error in result.stderr
        assert failed["exitCode"] is not None and (path.parent / f'player-{failed["index"]:04d}.log').is_file()
        assert len(run["trials"]) == failed["index"] == (2 if scenario == "early-exit" else 1)
        if scenario == "early-exit":
            first = run["trials"][0]
            assert first["index"] == 1 and first["ticks"] > 0 and first["error"] is None and first["exitCode"] == 0
            assert failed["exitCode"] == 17 and failed["ticks"] is None
        elif scenario == "timeout":
            assert failed["ticks"] is None and failed["player"] is None
        elif scenario == "bad-token":
            assert failed["ticks"] > 0 and failed["player"] is None
        else:
            assert failed["exitCode"] == 18 and failed["ticks"] > 0 and failed["player"]["unity"] == "6000.6.11f1"
        replay = invoke(cli, "report", path, code=1)
        assert "Incomplete run. Launch" in replay.stderr and error in replay.stderr and "median" not in replay.stdout

    # A successful trial from the partial run provides a schema-valid template with a known time scale.
    partial, = (output / "early-exit").glob("startup-*/run.json")
    known = read(partial)
    first = known["trials"][0]
    known.update(frequency=2000, launches=4,
                 trials=[dict(first, token=f"{i:032x}", index=i, ticks=t) for i, t in enumerate([2, 200, 10, 6], 1)])
    known_path = output / "known.json"
    write(known_path, known)
    report = invoke(cli, "report", known_path).stdout
    assert "4 launches: median 4.000 ms (range 1.000–100.000 ms)" in report, report
    # These Windows tick counts put the median exactly halfway between two displayed values.
    ticks = [14906236, 7000514]
    known.update(frequency=10000000, launches=2, trials=[dict(first, token=f"{i:032x}", index=i, ticks=t) for i, t in enumerate(ticks, 1)])
    boundary_path = output / "rounding-boundary.json"
    write(boundary_path, known)
    check_median(invoke(cli, "report", boundary_path).stdout, [t * 100 for t in ticks])
    print("Passed startup failure, partial evidence, and known-median replay checks.", flush=True)


def build_tools(root):
    """Build the CLI and the fake player. Returns the CLI command and the fixture executable."""
    project = root / "src/UniBench.Cli"
    fixture_project = root / "validation/PlayerFixture"
    for source in [project, fixture_project]:
        subprocess.run(["dotnet", "build", str(source), "-c", "Release"], check=True)
    cli = ["dotnet", str(project / "bin/Release/net10.0/UniBench.Cli.dll")]
    fixture = fixture_project / "bin/Release/net10.0" / ("PlayerFixture.exe" if os.name == "nt" else "PlayerFixture")
    return cli, fixture


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--build-manifest", type=Path, action="append", default=[],
                        help="Check a native player as well. Repeat for additional backends.")
    args = parser.parse_args()
    if platform.system() not in ("Windows", "Darwin"):
        parser.error("Run startup collection on Windows or macOS.")
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="startup-validation-", dir=artifacts))
    print(f"Startup evidence: {output}", flush=True)
    cli, fixture = build_tools(root)
    check_protocol(cli, fixture, output)
    for i, path in enumerate(args.build_manifest, 1):
        check_player(cli, read(path), output / f"player-{i}")


if __name__ == "__main__":
    main()
