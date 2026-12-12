"""Black-box comparison checks. Optionally exercise a known slower candidate player."""

from archive import SCHEMA, read, write as save
from balanced_sign import tails
from functools import lru_cache
from startup import build_tools

import argparse
import json
import math
from pathlib import Path
import statistics
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-player", type=Path)
    parser.add_argument("--candidate-player", type=Path)
    parser.add_argument("--case", default="chunks.generate/v1")
    parser.add_argument("--out", type=Path, default=Path("artifacts"))
    args = parser.parse_args()
    if bool(args.baseline_player) != bool(args.candidate_player):
        parser.error("Supply both players for a regression experiment.")
    cli, fixture = build_tools(Path(__file__).resolve().parents[1])
    cli.append("compare")

    @lru_cache(None)
    def schedule(blocks, seed=19):
        return subprocess.check_output([fixture, "--block-order", str(blocks), str(seed)], text=True).strip()

    def compare(*options, exit_code, json_result=True):
        fmt = [] if "md" in options else ["--format", "json"]
        p = subprocess.run(cli + list(map(str, options)) + fmt + ["--ci"], capture_output=True, encoding="utf-8")
        assert p.returncode == exit_code, (p.returncode, p.stderr, p.stdout)
        if "md" in options:
            return p.stdout
        return json.loads(p.stdout) if json_result else p.stderr

    with tempfile.TemporaryDirectory() as tmp:
        paths = [Path(tmp, arm + ".json") for arm in ["baseline", "candidate"]]

        def write(ratios, *, paired=True, family=1, confidence=0.95, flat=False, seed=19):
            order = schedule(len(ratios), seed)
            for side, path in enumerate(paths):
                gate = dict(thresholdPercent=5, confidence=confidence, familySize=family, allowChange="", checkMeasurementQuality=True)
                plan = dict(experiment="30cbf3c2-51d5-48de-85f8-7b9beced15ad", seed=seed, order=order,
                            arm=path.stem, gate=gate)
                player = dict(backend="mono", unity="6000.6.11f1", buildGuid=f"{side + 1:032x}", platform="WindowsPlayer",
                              cpu="test", development=False, scripts="release", burst="absent",
                              buildSettings=dict(il2cppCompilerConfiguration="not-applicable",
                                                 il2cppCodeGeneration="not-applicable", managedStrippingLevel="Disabled",
                                                 incrementalGc="enabled", managedCodeVariant="Release", burstSafetyChecks="not-applicable"))
                trials = []
                for i, ratio in enumerate(ratios):
                    # A common time trend makes a pooled comparison different from a paired comparison.
                    ticks = 10000 if flat else (i + 1) * 10000
                    trial = dict(index=i + 1, token=f"{2 * i + side + 1:032x}", ticks=round(ticks * ratio) if side else ticks,
                                 player=player, exitCode=0, error=None)
                    if paired:
                        trial["sequence"] = 2 * i + (1 if order[i] == "AB"[side] else 2)
                    trials.append(trial)
                run = dict(type="startup-run", schema=SCHEMA, metric="process-launch-to-after-scene-load-receipt", frequency=1000000,
                           tool="test", cooldownMs=0, affinity="all",
                           executable=path.stem, hostOs="test", hostArchitecture="X64",
                           startedUtc="2026-01-01T00:00:00Z", launches=len(trials), timeoutSeconds=60,
                           headless=True, trials=trials)
                if paired:
                    run["pairing"] = plan
                save(path, run)

        for ratios, expected, verdict in [
            ([1] * 6, 3, "insufficient"), ([1] * 7, 0, "no-regression"),
            ([1.05] * 8, 0, "no-regression"), ([1.2] * 8, 2, "regression"),
            ([0.8] * 8, 0, "improvement"), ([0.975] * 8, 0, "no-regression"), ([1, 1, 1, 1, 4, 4, 4], 3, "inconclusive"),
            ([1] * 1025, 0, "no-regression"),
        ]:
            write(ratios)
            result = compare(*paths, exit_code=expected)
            assert result["verdict"] == verdict
            assert math.isclose(result["effectRatio"], math.exp(statistics.median(map(math.log, ratios))))
            interval = result["interval"]
            if interval:
                n = len(ratios)
                k = interval["lowerRank"]
                assert interval["coverage"] >= 0.95
                if n < 100:
                    worst, total = tails(n)
                    assert 40 * worst[k - 1] <= total < 40 * worst[k]
                    assert math.isclose(1 - 2 * worst[k - 1] / total, interval["coverage"])
                assert [interval["lower"], interval["upper"]] == [sorted(ratios)[k - 1], sorted(ratios)[-k]]
            else:
                assert expected == 3
        # A decisive-looking startup slowdown in preliminary data cannot fail CI.
        write([1.2] * 8)
        for path in paths:
            run = read(path)
            run["pairing"]["preliminary"] = True
            save(path, run)
        result = compare(*paths, exit_code=3)
        assert result["verdict"] == "descriptive" and result["interval"]["lower"] > 1.05
        assert "Preliminary" in result["reason"]
        # Count schedules for all slot-pattern weights independently of the CLI.
        for n in (*range(7, 15), 24, 47, 48):
            worst, total = tails(n)
            needed = next(m for m in range(1, n + 1) if 40 * worst[n - m] <= total)
            for above in (needed - 1, needed):
                write([1.08] * above + [1.05] * (n - above))
                detected = above == needed
                result = compare(*paths, exit_code=2 if detected else 3)
                assert result["verdict"] == ("regression" if detected else "inconclusive")
                assert math.isclose(result["interval"]["coverage"], 1 - 2 * worst[n - needed] / total)
        # Same build, slots 1000/1100 in the first half, then 1100/1000.
        # Replay every balanced six-pair order, including the former false regression.
        seen_orders = set()
        for seed in range(2000):
            order = schedule(6, seed)
            if order in seen_orders:
                continue
            seen_orders.add(order)
            write([1] * 6, seed=seed)
            for side, path in enumerate(paths):
                run = read(path)
                for i, trial in enumerate(run["trials"]):
                    first = order[i] == "AB"[side]
                    trial["ticks"] = 1000 if first == (i < 3) else 1100
                    trial["player"]["buildGuid"] = "a" * 32
                save(path, run)
            result = compare(*paths, exit_code=3)
            assert result["verdict"] == "insufficient" and result["interval"] is None
            if len(seen_orders) == math.comb(6, 3):
                break
        assert len(seen_orders) == 20
        for field in ("hostOs", "hostArchitecture", "affinity"):
            write([1] * 6)
            for path in paths:
                save(path, dict(read(path), **{field: ""}))
            result = compare(*paths, exit_code=1)
            assert result["verdict"] == "incompatible" and field in result["reason"]
        for guid in ("editor", "not-a-guid", "0" * 32):
            write([1] * 6)
            candidate = read(paths[1])
            for trial in candidate["trials"]:
                trial["player"]["buildGuid"] = guid
            save(paths[1], candidate)
            assert "Invalid player build GUID" in compare(*paths, exit_code=1, json_result=False)
        write([1] * 6)
        candidate = read(paths[1])
        for source in paths:
            candidate["trials"][0]["token"] = read(source)["trials"][1]["token"]
            save(paths[1], candidate)
            assert "Duplicate launch token" in compare(*paths, exit_code=1, json_result=False)
        # Observed changes use matched blocks even when the arms share a time trend.
        # With this even sample, the median absolute change differs from the absolute median change.
        write([0.5, 1.25, 0.75, 1.5])
        result = compare(*paths, exit_code=3)
        assert "at least 7 blocks" in result["reason"]
        assert result["interval"] is None and result["pairChanges"] == dict(
            count=4, minPercent=-50, maxPercent=50, medianAbsolutePercent=37.5)
        assert "median absolute change 37.50%" in compare(*paths, "--format", "md", exit_code=3)
        # Five pairs just cover 90%. Decimal precision must survive replay.
        write([1] * 5, confidence=0.9)
        assert compare(*paths, exit_code=0)["interval"] is not None
        for path in paths:
            path.write_text(path.read_text().replace('"confidence": 0.9', '"confidence": 0.9000000000000000000000000001'))
        assert "at least 7 blocks" in compare(*paths, exit_code=3)["reason"]
        write([1.5, 0.5, 2, 1, 0.25])
        default = compare(*paths, exit_code=3)
        result = compare(*paths, "--timeline", exit_code=3)
        timeline = result.pop("timeline")
        assert result == default and "timeline" not in default
        assert [b["order"] for b in timeline["blocks"]] == ["AB" if first == "A" else "BA" for first in schedule(5)]
        assert [b["block"] for b in timeline["blocks"]] == [1, 2, 3, 4, 5]
        assert [b["candidate"] for b in timeline["blocks"]] == [15, 10, 60, 40, 12.5]
        assert timeline["blocks"][1]["changePercent"] == -50 and timeline["blocks"][1]["baseline"] == 20
        assert timeline["blocksPerHalf"] == 2 and timeline["baseline"]["first"] == 15 and timeline["baseline"]["last"] == 45
        assert timeline["candidate"]["first"] == 12.5 and timeline["candidate"]["last"] == 26.25
        assert "Candidate (ms)" in compare(*paths, "--timeline", "--format", "md", exit_code=3)
        write([1])
        single = compare(*paths, "--timeline", exit_code=3)["timeline"]
        assert len(single["blocks"]) == 1 and single["blocksPerHalf"] == 0 and single["baseline"] is None
        write([1, 1], paired=False)
        assert "timeline" not in compare(*paths, "--timeline", exit_code=3)
        # Stability caveats annotate a paired verdict without changing it.
        write([1, 1.001, 0.999, 1] * 2, flat=True)
        quiet = compare(*paths, exit_code=0)
        assert quiet["stability"]["caveats"] == [] and quiet["stability"]["baselineDriftPercent"] == 0
        assert quiet["stability"]["abBlocks"] == quiet["stability"]["baBlocks"] == 4
        write([1, 1.001, 0.999, 1] * 2)
        drifting = compare(*paths, exit_code=0)
        assert drifting["verdict"] == "no-regression" and drifting["stability"]["caveats"][0].startswith("Session drift")
        assert "Caveat: Session drift" in compare(*paths, "--format", "md", exit_code=0)
        # A genuine 20% case difference contributes no noise when its paired ratio is constant.
        write([1.2] * 8, flat=True)
        for path in paths:
            run = read(path)
            for trial in run["trials"][4:]:
                trial["ticks"] = round(trial["ticks"] * 1.04)
            save(path, run)
        assert any("Session drift" in c for c in compare(*paths, exit_code=2)["stability"]["caveats"])
        write([1 if first == "A" else 1.1 for first in schedule(8)], flat=True)
        ordered = compare(*paths, exit_code=3)["stability"]
        assert ordered["abChangePercent"] == 0 and math.isclose(ordered["baChangePercent"], 10)
        assert any(c.startswith("Launch order effect") for c in ordered["caveats"])
        # 21/20 is exactly the threshold, even when conversion to milliseconds rounds the ratio up.
        write([1.05] * 7)
        for side, path in enumerate(paths):
            run = read(path)
            run["frequency"] = 97
            for trial in run["trials"]:
                trial["ticks"] = (20 + side) * 161
            save(path, run)
        assert compare(*paths, exit_code=0)["verdict"] == "no-regression"
        for field, value in (("cpu", ""), ("managedStrippingLevel", "invalid")):
            write([1] * 6)
            for path in paths:
                run = read(path)
                for trial in run["trials"]:
                    player = trial["player"]
                    (player if field == "cpu" else player["buildSettings"])[field] = value
                save(path, run)
            assert field.lower() in compare(*paths, exit_code=1, json_result=False).lower()
        write([1] * 6)
        # Matching unknown values cannot establish that both Burst players used the same checks.
        for path in paths:
            run = read(path)
            for trial in run["trials"]:
                trial["player"]["burst"] = "enabled"
                trial["player"]["buildSettings"]["burstSafetyChecks"] = "unknown"
            save(path, run)
        result = compare(*paths, exit_code=1)
        assert any(d["dimension"] == "burstSafetyChecks" and d["disposition"] == "unverified" for d in result["differences"])
        # Hybrid CPUs run the same code at different speeds on different cores, so the launch affinity is a condition.
        write([1] * 6)
        edited = read(paths[1])
        edited["affinity"] = "0xFFFF"
        save(paths[1], edited)
        result = compare(*paths, exit_code=1)
        assert result["verdict"] == "incompatible"
        assert dict(dimension="affinity", baseline="all", candidate="0xFFFF", disposition="incompatible") in result["differences"]
        write([1.2] * 6, family=2)
        assert compare(*paths, exit_code=3)["verdict"] == "insufficient"
        write([1.2] * 5, confidence=0.9)
        assert compare(*paths, exit_code=2)["interval"]["lowerRank"] == 1
        assert "recorded" in compare(*paths, "--threshold-percent", 20, exit_code=1, json_result=False)
        assert "roles" in compare(*reversed(paths), exit_code=1, json_result=False)
        edited = read(paths[1])
        edited["trials"][0]["sequence"] = 0
        save(paths[1], edited)
        assert "sequence" in compare(*paths, exit_code=1, json_result=False)
        for side, path in enumerate(paths):
            run = read(path)
            run["pairing"]["order"] = "A" * len(run["trials"])
            for i, trial in enumerate(run["trials"]):
                trial["sequence"] = 2 * i + 1 + side
            save(path, run)
        assert "block order" in compare(*paths, exit_code=1, json_result=False)
        for variant in ("Instrumented", "Checked", "Debug", "unrecorded", "not-applicable"):
            write([1] * 6, paired=False)
            edited = read(paths[1])
            for trial in edited["trials"]:
                trial["player"]["buildSettings"]["managedCodeVariant"] = variant
                if variant == "Debug":
                    trial["player"]["scripts"] = "debug"
            save(paths[1], edited)
            if variant == "not-applicable":
                assert "managedCodeVariant" in compare(*paths, exit_code=1, json_result=False)
                continue
            assert compare(*paths, exit_code=1)["verdict"] == "incompatible"
            if variant == "unrecorded":
                assert compare(*paths, "--allow-change", "managedCodeVariant", exit_code=1)["verdict"] == "incompatible"
            else:
                declared = compare(*paths, "--allow-change", "managedCodeVariant", exit_code=3)
                assert dict(dimension="managedCodeVariant", baseline="Release", candidate=variant,
                            disposition="declared change") in declared["differences"]
        write([1.2] * 8, paired=False)
        result = compare(*paths, exit_code=3)
        assert result["interval"] is None and result["pairChanges"] is None and result["verdict"] == "descriptive"
        edited = read(paths[1])
        for trial in edited["trials"]:
            trial["player"]["backend"] = "il2cpp"
            trial["player"]["buildSettings"].update(il2cppCompilerConfiguration="Release", il2cppCodeGeneration="OptimizeSpeed")
        save(paths[1], edited)
        assert compare(*paths, exit_code=1)["verdict"] == "incompatible"
        assert compare(*paths, "--allow-change", "backend", exit_code=3)["verdict"] == "descriptive"
        edited["trials"] = edited["trials"][:2]
        edited["trials"][-1].update(error="timeout", exitCode=1)
        save(paths[1], edited)
        result = compare(*paths, exit_code=1)
        assert result["pairChanges"] is None
        assert result["verdict"] == "incomplete" and result["candidate"]["launches"]["failureRate"] == 0.5
        write([1] * 7)
        for side, path in enumerate(paths):
            run = read(path)
            for trial in run["trials"]:
                trial["player"].update(backend="il2cpp", buildSettings=dict(
                    il2cppCompilerConfiguration=["Release", "Master"][side], il2cppCodeGeneration="OptimizeSpeed",
                    managedStrippingLevel="Minimal", incrementalGc="enabled", managedCodeVariant="Release", burstSafetyChecks="not-applicable"))
            save(path, run)
        result = compare(*paths, exit_code=1)
        assert result["verdict"] == "incompatible" and result["interval"] is None
        assert dict(dimension="il2cppCompilerConfiguration", baseline="Release", candidate="Master",
                    disposition="incompatible") in result["differences"]
        for path in paths:
            run = read(path)
            run["pairing"]["gate"]["allowChange"] = "il2cppCompilerConfiguration"
            save(path, run)
        assert compare(*paths, exit_code=0)["verdict"] == "no-regression"
        candidate = read(paths[1])
        candidate["trials"][0]["player"]["buildSettings"]["managedStrippingLevel"] = "High"
        save(paths[1], candidate)
        assert "metadata changed between launches" in compare(*paths, exit_code=1, json_result=False)
    print("Passed comparison contract checks.")

    if args.baseline_player:
        live = compare("--baseline-player", args.baseline_player, "--candidate-player", args.candidate_player,
                       "--case", args.case, "--headless", "--blocks", 8, "--seed", 73, "--threshold-percent", 10,
                       "--out", args.out, exit_code=2)
        assert live["interval"]["lower"] > 1.1
        assert compare(live["baseline"]["path"], live["candidate"]["path"], exit_code=2) == live
        print("Verified live regression and offline replay:", live["candidate"]["path"])


if __name__ == "__main__":
    main()
