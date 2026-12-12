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
            for p in root.rglob("*") if p.is_file() and ".git" not in p.relative_to(root).parts}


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

    # The player must keep its source revision after the original checkout is edited.
    def git(*args):
        return subprocess.check_output(["git", "-C", str(project), *args], encoding="utf-8").strip()
    git("init", "--quiet")
    git("add", ".")
    git("-c", "user.name=UniBench fixture", "-c", "user.email=fixture@invalid", "commit", "--quiet", "-m", "Benchmark fixture")
    revision = git("rev-parse", "HEAD")
    # The local package is its own checkout. Its edits are invisible to the project's worktree state.
    if not args.tarball:
        def package_git(*args):
            return subprocess.check_output(["git", "-C", str(package), *args], encoding="utf-8").strip()
        package_git("init", "--quiet")
        package_git("add", ".")
        package_git("-c", "user.name=UniBench fixture", "-c", "user.email=fixture@invalid", "commit", "--quiet", "-m", "Package")
        package_revision = package_git("rev-parse", "HEAD")

    def build(status):
        if args.tarball:
            with tarfile.open(out / dependency, "w:gz") as archive:
                archive.add(package, arcname="package")
        before = snapshot(project, package)
        start = time.monotonic()
        path = subprocess.check_output(cmd, encoding="utf-8").strip()
        elapsed = time.monotonic() - start
        result = json.loads(Path(path).read_text(encoding="utf-8"))
        assert snapshot(project, package) == before
        assert result["status"] == "verified" and result["observedPlayer"]["backend"] == args.backend
        assert result["libraryCache"]["status"] == status, result["libraryCache"]
        assert 0 < result["buildElapsedMs"] <= elapsed * 1000, result["buildElapsedMs"]
        print(f"{args.backend} {status} {elapsed:.1f}s {path}", flush=True)
        return result, {case["id"] for case in result["cases"]}

    first, cases = build("cold")
    assert first["observedPlayer"]["provenance"] == first["provenance"]
    assert first["provenance"]["benchmarkCommit"] == revision and first["provenance"]["benchmarkWorktree"] == "clean"
    assert first["provenance"]["benchmarkChanges"] == "" and first.get("sourceChanges") is None
    if args.tarball:
        digest = hashlib.sha256((out / dependency).read_bytes()).hexdigest()
        assert first["provenance"]["packageSources"] == f"com.akeit0.unibench=archive (sha256:{digest})"
    else:
        assert first["provenance"]["packageSources"] == f"com.akeit0.unibench={package_revision} (clean)"
    assert {"test/reset", "chunks.generate/v1"} <= cases, cases
    # Generated benchmark groups are separate sources and survive deletion of FixtureCases.cs.
    expected_after_edit = {case for case in cases if not case.startswith("test/")} - {"chunks.generate/v1"}
    expected_after_edit.add("chunks.generate/v2")
    library = Path(first["libraryCache"]["directory"]) / "Library"
    marker = library / "unibench-cache-test.txt"
    marker.write_text("reused")
    # The warm build must drop a deleted registration and recompile a changed local package.
    (project / "Assets/FixtureCases.cs").unlink()
    (project / "Assets/FixtureCases.cs.meta").unlink()
    untracked = project / "source-note.txt"
    untracked.write_bytes(b"not in HEAD")
    code = sample / "ChunkBenchmark.cs"
    code.write_text(code.read_text().replace("chunks.generate/v1", "chunks.generate/v2"))
    second, cases = build("reused")
    assert second["provenance"]["benchmarkCommit"] == revision and second["provenance"]["benchmarkWorktree"] == "dirty"
    assert second["provenance"]["builderModuleId"] == first["builder"]["moduleId"]
    # The deleted file is a tracked change. The patch beside the build reproduces it from the commit.
    assert second["provenance"]["benchmarkChanges"].startswith("sha256:")
    changes = json.loads((Path(second["player"]).parents[1] / second["sourceChanges"]).read_text(encoding="utf-8"))
    assert changes["commit"] == revision and changes["changes"] == second["provenance"]["benchmarkChanges"]
    patch = (Path(second["player"]).parents[1] / changes["trackedPatch"]).read_text(encoding="utf-8")
    assert "Assets/FixtureCases.cs" in patch and changes["untrackedFiles"] == ["source-note.txt"]
    patch_bytes = (Path(second["player"]).parents[1] / changes["trackedPatch"]).read_bytes()
    note_hash = hashlib.sha256(untracked.read_bytes()).hexdigest()
    fingerprint = hashlib.sha256(patch_bytes + b"\0untracked\0source-note.txt\0" + note_hash.encode() + b"\n")
    assert changes["changes"] == "sha256:" + fingerprint.hexdigest()
    if not args.tarball:
        packages = second["provenance"]["packageSources"]
        assert packages.startswith(f"com.akeit0.unibench={package_revision} (dirty, sha256:"), packages
    assert first["buildGuid"] != second["buildGuid"]
    assert cases == expected_after_edit, cases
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
    assert cases == expected_after_edit and marker.read_text() == "reused"
    subprocess.run([*cli, "run", "--player", second["player"], "--case", "chunks.generate/v2",
                    "--launches", "1", "--batches", "2", "--headless", "--out", str(out)], check=True)


if __name__ == "__main__":
    main()
