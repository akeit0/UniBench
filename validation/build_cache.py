"""Build twice through Unity Pipeline and verify Library reuse and input invalidation."""
import argparse
import hashlib
import json
import platform
import shutil
import subprocess
import tarfile
import tempfile
import time
from pathlib import Path


def snapshot(*roots):
    return {p: hashlib.sha256(p.read_bytes()).digest() for root in roots
            for p in root.rglob("*") if p.is_file()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backend", required=True, choices=["mono", "il2cpp", "coreclr"])
    parser.add_argument("--editor-version", required=True)
    parser.add_argument("--tarball", action="store_true", help="Replace the local package tarball in place between builds")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parents[1]
    artifacts = repo / "artifacts"
    artifacts.mkdir(exist_ok=True)
    out = Path(tempfile.mkdtemp(prefix=f"cache-{args.backend}-", dir=artifacts))
    project = out / "Game"
    package = out / "RuntimePackage"
    shutil.copytree(repo / "validation/SmokeProject", project)
    shutil.copytree(repo / "Packages/com.akeit0.unibench", package)
    sample = package / "CacheTest"
    shutil.copytree(package / "Samples~/ChunkGeneration", sample)
    dependency = "RuntimePackage.tgz" if args.tarball else "RuntimePackage"
    (project / "Packages/manifest.json").write_text(json.dumps({
        "dependencies": {"com.akeit0.unibench": "file:../../" + dependency}}))
    cli_project = repo / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", str(cli_project), "-c", "Release"], check=True)
    cli = ["dotnet", str(cli_project / "bin/Release/net10.0/UniBench.Cli.dll")]
    cmd = [*cli, "build", "--project", str(project), "--out", str(out),
           "--target", "win-x64" if platform.system() == "Windows" else "macos-arm64",
           "--backend", args.backend, "--editor-version", args.editor_version, "--cache-dir", str(out / "cache")]

    def build(status):
        if args.tarball:
            with tarfile.open(out / dependency, "w:gz") as archive:
                archive.add(package, arcname="package")
        before = snapshot(project, package)
        start = time.monotonic()
        path = subprocess.check_output(cmd, encoding="utf-8").strip()
        result = json.loads(Path(path).read_text(encoding="utf-8"))
        assert snapshot(project, package) == before
        assert result["status"] == "verified" and result["observedPlayer"]["backend"] == args.backend
        assert result["libraryCache"]["status"] == status, result["libraryCache"]
        print(f"{args.backend} {status} {time.monotonic() - start:.1f}s {path}", flush=True)
        return result, {case["id"] for case in result["cases"]}

    first, cases = build("cold")
    assert {"test/reset", "chunks.generate/v1"} <= cases, cases
    library = Path(first["libraryCache"]["directory"]) / "Library"
    marker = library / "unibench-cache-test.txt"
    marker.write_text("reused")
    # The warm build must drop a deleted registration and recompile a changed local package.
    (project / "Assets/FixtureCases.cs").unlink()
    (project / "Assets/FixtureCases.cs.meta").unlink()
    code = sample / "ChunkBenchmark.cs"
    code.write_text(code.read_text().replace("chunks.generate/v1", "chunks.generate/v2"))
    second, cases = build("reused")
    assert cases == {"chunks.generate/v2"}, cases
    assert first["libraryCache"]["directory"] == second["libraryCache"]["directory"]
    assert marker.read_text() == "reused" and Path(first["player"]).exists()
    # A compile error fails the build but must not discard the imported Library.
    broken = project / "Assets/UniBenchBroken.cs"
    broken.write_text("public class UniBenchBroken { int value = ; }\n")
    failed = subprocess.run(cmd, encoding="utf-8", capture_output=True)
    assert failed.returncode != 0, failed.stdout
    assert "Kept the Unity Library cache" in failed.stderr, failed.stderr
    assert marker.read_text() == "reused"
    broken.unlink()
    third, cases = build("reused")
    assert cases == {"chunks.generate/v2"} and marker.read_text() == "reused"
    subprocess.run([*cli, "run", "--player", second["player"], "--case", "chunks.generate/v2",
                    "--launches", "1", "--batches", "2", "--headless", "--out", str(out)], check=True)


if __name__ == "__main__":
    main()
