"""Build ordinary and benchmark Mono players from one project using Unity Pipeline."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import select
import shutil
import socket
import subprocess
import tempfile
import uuid

from startup import check_player, invoke, read


def check_normal(player, directory, list_request):
    executable = player
    if player.suffix == ".app":
        with (player / "Contents/Info.plist").open("rb") as plist:
            executable = player / "Contents/MacOS" / plistlib.load(plist)["CFBundleExecutable"]
    request = directory / "list.json"
    shutil.copyfile(list_request, request)
    log = directory / "normal-player.log"
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as listener:
        listener.bind(("127.0.0.1", 0))
        env = dict(os.environ, UNIBENCH_STARTUP_TOKEN=uuid.uuid4().hex,
                   UNIBENCH_STARTUP_PORT=str(listener.getsockname()[1]), UNIBENCH_STEADY_REQUEST=str(request))
        invoke([str(executable)], "-batchmode", "-nographics", "-logFile", log, "--verify-normal-player",
               env=env, timeout=60)
        assert not select.select([listener], [], [], 0)[0], "Ordinary player emitted a startup marker"
    assert not Path(str(request) + ".result").exists(), "Ordinary player answered a catalog request"
    assert "ordinary game reached its second frame" in log.read_text(encoding="utf-8")


def snapshot(project):
    return {p.relative_to(project): hashlib.sha256(p.read_bytes()).digest()
            for name in ("Assets", "Packages", "ProjectSettings") for p in (project / name).rglob("*") if p.is_file()}


def shipped_assemblies(player):
    data = player / "Contents/Resources/Data" if player.suffix == ".app" else player.with_name(player.stem + "_Data")
    return {p.stem for p in (data / "Managed").glob("*.dll")}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--editor-version", default="6000.3.28f1")
    parser.add_argument("--entities", metavar="VERSION", help="Also verify the optional ECS assemblies")
    args = parser.parse_args()
    windows = platform.system() == "Windows"
    if not windows and platform.system() != "Darwin":
        parser.error("Run on Windows x64 or macOS arm64.")
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    out = Path(tempfile.mkdtemp(prefix="opt-in-", dir=artifacts))
    print(f"Build evidence: {out}", flush=True)
    project = out / "Game"
    shutil.copytree(root / "validation/SmokeProject", project,
                    ignore=shutil.ignore_patterns("Library", "Temp", "Logs", "UserSettings"))
    (project / "ProjectSettings/ProjectVersion.txt").write_text(f"m_EditorVersion: {args.editor_version}\n")
    package = project / "Packages/com.akeit0.unibench"
    shutil.copytree(root / "Packages/com.akeit0.unibench", package)
    dependencies = {"com.unity.entities": args.entities} if args.entities else {}
    (project / "Packages/manifest.json").write_text(json.dumps({"dependencies": dependencies}))
    samples = package / "Samples~"
    for sample in samples.iterdir():
        if sample.is_dir() and (sample.name != "EntitiesCrowd" or args.entities):
            shutil.copytree(sample, project / "Assets" / sample.name)
    # A consumer registration with no source guard. The template's asmdef alone must gate it.
    (project / "Assets/BenchmarkAssembly/ConsumerCase.cs").write_text("""
using UniBench;
using UnityEngine;
static class ConsumerCase {
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Register() => BenchmarkSuite.Configure += s => s.Case("consumer/value").Measure(() => 42).Expect(42);
}
""")
    editor = project / "Assets/Editor"
    editor.mkdir(exist_ok=True)
    shutil.copy(root / "validation/opt_in/NormalBuild.cs", editor)
    (editor / "Verify.Editor.asmdef").write_text(json.dumps(dict(name="Verify.Editor", includePlatforms=["Editor"],
                                                               references=["Unity.Pipeline.Attributes"])))
    shutil.copy(root / "validation/opt_in/GameLoaded.cs", project / "Assets")
    invoke(["unity"], "pipeline", "install", "--project-path", project, "--version", "1.0.1", "--non-interactive")
    invoke(["unity"], "run", project, "--command", "verify_normal_build", "--no-tail",
           "--log-file", out / "normal-editor.log", "--timeout", "1200", "--non-interactive", timeout=1250)
    before = snapshot(project)
    cli_project = root / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", str(cli_project), "-c", "Release"], check=True)
    cli = ["dotnet", str(cli_project / "bin/Release/net10.0/UniBench.Cli.dll")]
    result = invoke(cli, "build", "--project", project, "--target", "win-x64" if windows else "macos-arm64",
                    "--backend", "mono", "--out", out, "--no-cache", timeout=1900)
    manifest = Path(result.stdout.strip())
    built = read(manifest)
    assert built["status"] == "verified" and built["scenes"] == ["Assets/Game.unity"] and not built["generatedScene"]
    assert before == snapshot(project), "Benchmark build changed the source project"
    normal = out / "normal" / ("Game.exe" if windows else "Game.app")
    definitions = [read(p) for p in package.rglob("*.asmdef")]
    names = {d["name"] for d in definitions if d.get("includePlatforms") != ["Editor"]}
    normal_assemblies = shipped_assemblies(normal)
    benchmark_assemblies = shipped_assemblies(Path(built["player"]))
    assert "UniBench.Editor" not in normal_assemblies | benchmark_assemblies
    assert "Assembly-CSharp" in normal_assemblies and not names.intersection(normal_assemblies), normal_assemblies
    assert not list(normal.parent.rglob("com.akeit0.unibench/build-settings.json"))
    assert built["buildSettings"]["managedStrippingLevel"] == built["observedPlayer"]["buildSettings"]["managedStrippingLevel"]
    expected = names if args.entities else names - {"UniBench.Entities", "UniBench.Samples.EntitiesCrowd"}
    assert expected <= benchmark_assemblies, expected - benchmark_assemblies
    check_normal(normal, out, manifest.parent / "verification/request-0001.json")
    catalog = invoke(cli, "list", "--player", built["player"], "--headless", "--out", out).stdout
    assert {"consumer/value", "test/reset", "chunks.generate/v1"} <= {line.split("\t")[0] for line in catalog.splitlines()}
    check_player(cli, built, out)
    invoke(cli, "run", "--player", built["player"], "--headless", "--case", "consumer/value", "--launches", 1,
           "--batches", 3, "--out", out)
    run, = out.glob("run-*/run.json")
    assert [b["lastResult"] for b in read(run)["trials"][0]["data"]["measured"]] == ["42"] * 3
    print("Passed normal player exclusion, benchmark assembly inclusion, startup, catalog and measurement.")


if __name__ == "__main__":
    main()
