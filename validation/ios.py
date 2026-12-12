"""Check an installed iOS IL2CPP build of validation/SmokeProject on a physical device."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile

from archive import read
from startup import invoke


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--device", required=True, help="Paired device selector from xcrun devicectl list devices")
    parser.add_argument("--bundle", required=True, help="Installed smoke app's bundle identifier")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parents[1]
    artifacts = repo / "artifacts"
    artifacts.mkdir(exist_ok=True)
    out = Path(tempfile.mkdtemp(prefix="ios-smoke-", dir=artifacts))
    print(f"Device evidence: {out}", flush=True)
    project = repo / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", project, "-c", "Release"], check=True)
    cli = ["dotnet", project / "bin/Release/net10.0/UniBench.Cli.dll"]
    collection = ["--player", args.bundle, "--device", args.device, "--out", out]
    catalog = invoke(cli, "list", *collection).stdout
    cases = ["test/reset", "test/frames.scene", "test/op.routine"]
    assert all(case + "\t" in catalog for case in cases), catalog
    suite = invoke(cli, "run", *collection, "--case", cases[0], "--case", cases[1], "--case", cases[2],
                   "--short", "--frames", 12, "--warmup-frames", 3, "--operations", 3, timeout=240)
    index = Path(suite.stdout.splitlines()[0])
    assert sorted(read(index)["cases"]) == sorted(cases)
    runs = sorted(index.parent.glob("case-*/run.json"))
    assert len(runs) == len(cases), runs
    thermal_states = {"nominal", "fair", "serious", "critical"}
    for path in runs:
        run = read(path)
        trial, = run["trials"]
        assert run["deviceModel"] and run["hostOs"].startswith("iOS ") and run["headless"] is False
        assert trial["error"] is None and trial["data"]["player"]["platform"] == "IPhonePlayer", trial
        assert trial["data"]["player"]["backend"] == "il2cpp" and not trial["data"]["player"]["development"]
        assert trial["data"]["thermalStateBefore"] in thermal_states and trial["data"]["thermalStateAfter"] in thermal_states, trial
    replay = invoke(cli, "report", index, "--format", "md").stdout
    assert "Device model:" in replay and all(case in replay for case in cases), replay
    exported = json.loads(invoke(cli, "report", index, "--format", "unity").stdout)
    assert exported["Player"]["BuildTarget"] == "iOS" and exported["Hardware"]["DeviceModel"] == run["deviceModel"]
    failed = invoke(cli, "run", *collection, "--case", "test/invalid", "--short", code=1)
    failed_trial, = read(Path(failed.stdout.splitlines()[0]))["trials"]
    assert "Result validation failed for test/invalid" in failed_trial["error"], failed_trial
    assert failed_trial["data"]["error"] == failed_trial["error"]
    # Run both arms against the same installed app to exercise fresh processes and offline paired replay.
    compare = invoke(cli, "compare", "--device", args.device, "--baseline-player", args.bundle,
                     "--candidate-player", args.bundle, "--case", "test/reset", "--blocks", 2,
                     "--target-ms", 1, "--warmup-ms", 1, "--batches", 4, "--out", out, "--format", "json", timeout=180)
    result = json.loads(compare.stdout)
    assert result == json.loads(invoke(cli, "compare", result["baseline"]["path"], result["candidate"]["path"], "--format", "json").stdout)
    assert result["verdict"] == "insufficient", result
    print("iOS catalog, batch, frame, operation, failed validation and paired replay passed.")


if __name__ == "__main__":
    main()
