"""Black-box comparison checks. Optionally exercise a known slower candidate player."""

import argparse
import json
import math
from pathlib import Path
import statistics
import subprocess
import tempfile


def signed_rank_tail(n):
    # Exact counts of the signed-rank statistic T under the null, as cumulative probabilities.
    counts = [1]
    for i in range(1, n + 1):
        nxt = counts + [0] * i
        for t, c in enumerate(counts):
            nxt[t + i] += c
        counts = nxt
    total, tail = 2 ** n, []
    running = 0
    for c in counts:
        running += c
        tail.append(running / total)
    return tail


def check_wilcoxon(write, compare, paths):
    observed = [1.10, 1.12, 1.08, 1.15, 1.11, 1.09, 1.13, 1.07, 1.14, 1.12, 1.10, 1.11]
    write(observed)
    sign = compare(*paths, exit_code=2)
    write(observed, method="wilcoxon")
    result = compare(*paths, exit_code=2)
    assert result["verdict"] == "regression" and result["gate"]["method"] == "wilcoxon"
    legend = compare(*paths, "--md", exit_code=2).lower()
    assert "hodges" in legend and "wilcoxon" in legend and "symmetr" in legend
    interval = result["interval"]
    # Ratios as the CLI sees them after rounding to whole ticks.
    ratios = [round((i + 1) * 10000 * r) / ((i + 1) * 10000) for i, r in enumerate(observed)]
    logs = [math.log(r) for r in ratios]
    walsh = sorted((logs[i] + logs[j]) / 2 for i in range(len(logs)) for j in range(i, len(logs)))
    tail = signed_rank_tail(len(logs))
    k = max(r for r in range(len(walsh) + 1) if r == 0 or tail[r - 1] <= 0.025)
    assert interval["lowerRank"] == k and interval["method"] == "wilcoxon", interval
    assert math.isclose(interval["coverage"], 1 - 2 * tail[k - 1])
    assert math.isclose(interval["lower"], math.exp(walsh[k - 1]), rel_tol=1e-9)
    assert math.isclose(interval["upper"], math.exp(walsh[-k]), rel_tol=1e-9)
    assert math.isclose(result["effectRatio"], math.exp(statistics.median(walsh)), rel_tol=1e-9)
    # Symmetric data: the signed-rank interval is narrower than the sign interval for the same blocks.
    assert interval["upper"] - interval["lower"] < sign["interval"]["upper"] - sign["interval"]["lower"]
    # Replay keeps the method chosen before collection.
    assert "recorded" in compare(*paths, "--interval", "sign", exit_code=1, json_result=False)
    # Five blocks cannot give a two-sided 95% interval, 2/32 > 0.05. Six can, from the extremes.
    write([1.2] * 5, method="wilcoxon")
    assert compare(*paths, exit_code=3)["verdict"] == "insufficient"
    write([1.2] * 6, method="wilcoxon")
    assert compare(*paths, exit_code=2)["interval"]["lowerRank"] == 1
    # More than 400 blocks uses the normal approximation.
    write([1, 1.01, 0.99] * 150, method="wilcoxon")
    large = compare(*paths, exit_code=0)
    assert large["verdict"] == "no-regression" and 0.95 <= large["interval"]["coverage"] < 0.951, large["interval"]
    write([1.2] * 6)
    assert compare(*paths, exit_code=2)["gate"]["method"] == "sign"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-player", type=Path)
    parser.add_argument("--candidate-player", type=Path)
    parser.add_argument("--case", default="chunks.generate/v1")
    parser.add_argument("--out", type=Path, default=Path("artifacts"))
    args = parser.parse_args()
    if bool(args.baseline_player) != bool(args.candidate_player):
        parser.error("Supply both players for a regression experiment.")
    project = Path(__file__).resolve().parents[1] / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", str(project), "-c", "Release"], check=True)
    cli = ["dotnet", str(project / "bin/Release/net10.0/UniBench.Cli.dll"), "compare"]

    def compare(*options, exit_code, json_result=True):
        fmt = [] if "--md" in options else ["--json"]
        p = subprocess.run(cli + list(map(str, options)) + fmt + ["--ci"], capture_output=True, encoding="utf-8")
        assert p.returncode == exit_code, (p.returncode, p.stderr, p.stdout)
        if "--md" in options:
            return p.stdout
        return json.loads(p.stdout) if json_result else p.stderr

    with tempfile.TemporaryDirectory() as tmp:
        paths = [Path(tmp, arm + ".json") for arm in ["baseline", "candidate"]]

        def write(ratios, *, paired=True, family=1, confidence=0.95, method=None):
            order = ("AB" * len(ratios))[:len(ratios)]
            for side, path in enumerate(paths):
                gate = dict(thresholdPercent=5, confidence=confidence, familySize=family, allowChange="",
                            method=method or "sign")
                plan = dict(experiment="30cbf3c2-51d5-48de-85f8-7b9beced15ad", seed=19, order=order,
                            arm=path.stem, gate=gate)
                player = dict(backend="mono", unity="test", buildGuid=path.stem, platform="WindowsPlayer",
                              cpu="test", development=False, scripts="release", burst="absent",
                              buildSettings=dict(il2cppCompilerConfiguration="not-applicable",
                                                 il2cppCodeGeneration="not-applicable", managedStrippingLevel="Disabled",
                                                 incrementalGc="enabled", burstSafetyChecks="not-applicable"))
                trials = []
                for i, ratio in enumerate(ratios):
                    # A common time trend makes a pooled comparison different from a paired comparison.
                    ticks = (i + 1) * 10000
                    trial = dict(index=i + 1, ticks=round(ticks * ratio) if side else ticks,
                                 player=player, exitCode=0, error=None)
                    if paired:
                        trial["sequence"] = 2 * i + (1 if order[i] == "AB"[side] else 2)
                    trials.append(trial)
                run = dict(schema=1, metric="process-launch-to-after-scene-load-receipt", frequency=1000000,
                           tool="test", cooldownMs=0,
                           executable=path.stem, hostOs="test", hostArchitecture="X64",
                           startedUtc="2026-01-01T00:00:00Z", launches=len(trials), timeoutSeconds=60,
                           headless=True, trials=trials)
                if paired:
                    run["pairing"] = plan
                path.write_text(json.dumps(run), encoding="utf-8")

        for ratios, expected, verdict in [
            ([1] * 5, 3, "insufficient"), ([1] * 6, 0, "no-regression"),
            ([1.05] * 8, 0, "no-regression"), ([1.2] * 8, 2, "regression"),
            ([0.8] * 8, 0, "improvement"), ([0.975] * 8, 0, "no-regression"), ([1, 1, 1, 4, 4, 4], 3, "inconclusive"),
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
                coverage = 1 - 2 * sum(math.comb(n, j) for j in range(k)) / 2**n
                assert coverage >= 0.95 and math.isclose(coverage, interval["coverage"])
                assert coverage - 2 * math.comb(n, k) / 2**n < 0.95
                assert [interval["lower"], interval["upper"]] == [sorted(ratios)[k - 1], sorted(ratios)[-k]]
            else:
                assert expected == 3
        check_wilcoxon(write, compare, paths)
        # 21/20 is exactly the threshold, even when conversion to milliseconds rounds the ratio up.
        write([1.05] * 6)
        for side, path in enumerate(paths):
            run = json.loads(path.read_text())
            run["frequency"] = 97
            for trial in run["trials"]:
                trial["ticks"] = (20 + side) * 161
            path.write_text(json.dumps(run))
        assert compare(*paths, exit_code=0)["verdict"] == "no-regression"
        # Matching unknown values cannot establish that both Burst players used the same checks.
        for path in paths:
            run = json.loads(path.read_text())
            for trial in run["trials"]:
                trial["player"]["burst"] = "enabled"
                trial["player"]["buildSettings"]["burstSafetyChecks"] = "unknown"
            path.write_text(json.dumps(run))
        result = compare(*paths, exit_code=1)
        assert any(d["dimension"] == "burstSafetyChecks" and d["disposition"] == "unverified" for d in result["differences"])
        write([1.2] * 6, family=2)
        assert compare(*paths, exit_code=3)["verdict"] == "insufficient"
        write([1.2] * 5, confidence=0.9375)
        assert compare(*paths, exit_code=2)["interval"]["lowerRank"] == 1
        assert "recorded" in compare(*paths, "--threshold-percent", 20, exit_code=1, json_result=False)
        assert "roles" in compare(*reversed(paths), exit_code=1, json_result=False)
        edited = json.loads(paths[1].read_text())
        edited["trials"][0]["sequence"] = 1
        paths[1].write_text(json.dumps(edited))
        assert "sequence" in compare(*paths, exit_code=1, json_result=False)
        write([1.2] * 8, paired=False)
        result = compare(*paths, exit_code=3)
        assert result["interval"] is None and result["verdict"] == "descriptive"
        edited = json.loads(paths[1].read_text())
        for trial in edited["trials"]:
            trial["player"]["backend"] = "il2cpp"
        paths[1].write_text(json.dumps(edited))
        assert compare(*paths, exit_code=1)["verdict"] == "incompatible"
        assert compare(*paths, "--allow-change", "backend", exit_code=3)["verdict"] == "descriptive"
        edited["trials"] = edited["trials"][:2]
        edited["trials"][-1].update(error="timeout", exitCode=1)
        paths[1].write_text(json.dumps(edited))
        result = compare(*paths, exit_code=1)
        assert result["verdict"] == "incomplete" and result["candidate"]["launches"]["failureRate"] == 0.5
        write([1] * 6)
        for side, path in enumerate(paths):
            run = json.loads(path.read_text())
            for trial in run["trials"]:
                trial["player"].update(backend="il2cpp", buildSettings=dict(
                    il2cppCompilerConfiguration=["Release", "Master"][side], il2cppCodeGeneration="OptimizeSpeed",
                    managedStrippingLevel="Minimal", incrementalGc="enabled", burstSafetyChecks="not-applicable"))
            path.write_text(json.dumps(run))
        result = compare(*paths, exit_code=1)
        assert result["verdict"] == "incompatible" and result["interval"] is None
        assert dict(dimension="il2cppCompilerConfiguration", baseline="Release", candidate="Master",
                    disposition="incompatible") in result["differences"]
        for path in paths:
            run = json.loads(path.read_text())
            run["pairing"]["gate"]["allowChange"] = "il2cppCompilerConfiguration"
            path.write_text(json.dumps(run))
        assert compare(*paths, exit_code=0)["verdict"] == "no-regression"
        candidate = json.loads(paths[1].read_text())
        candidate["trials"][0]["player"]["buildSettings"]["managedStrippingLevel"] = "High"
        paths[1].write_text(json.dumps(candidate))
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
