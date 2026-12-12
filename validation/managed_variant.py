"""Exercise Unity 6.6+ managed code variants in native Mono timing and allocation players."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from archive import read


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--editor-version", default="6000.6.11f1")
    version = parser.parse_args().editor_version
    root = Path(__file__).resolve().parents[1]
    artifacts = root / "artifacts"
    artifacts.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="managed-variant-", dir=artifacts))
    print(f"Build and player logs: {output}", flush=True)
    project = output / "Project"
    editor_scripts = project / "Assets/Editor"
    editor_scripts.mkdir(parents=True)
    (project / "ProjectSettings").mkdir()
    (project / "ProjectSettings/ProjectVersion.txt").write_text(f"m_EditorVersion: {version}\n")
    (project / "Packages").mkdir()
    package = "com.akeit0.unibench"
    shutil.copytree(root / "Packages" / package, output / package)
    (project / "Packages/manifest.json").write_text(json.dumps({"dependencies": {package: "file:../../" + package}}))
    (project / "Assets/Case.cs").write_text("""#if UNIBENCH
using UniBench;
public static class VariantCase
{
    static byte[] buffer;
    [BenchmarkRegistration]
    internal static void Register(BenchmarkSuite suite) => suite.Case("test/managed-variant").Measure(Work);
    static int Work()
    {
#if UNITY_ENABLE_CHECKS
        buffer = new byte[64];
        return buffer.Length;
#else
        return 0;
#endif
    }
}
#endif
""")
    (editor_scripts / "SetVariant.cs").write_text("""using UnityEditor;
using UnityEditor.Build;
public static class SetVariant
{
    public static void Release() => Apply(ManagedCodeVariant.Release);
    public static void Checked() => Apply(ManagedCodeVariant.Checked);
    static void Apply(ManagedCodeVariant variant)
    {
        PlayerSettings.SetManagedCodeVariant(NamedBuildTarget.Standalone, variant);
        AssetDatabase.SaveAssets();
    }
}
""")
    cli_project = root / "src/UniBench.Cli"
    subprocess.run(["dotnet", "build", cli_project, "-c", "Release"], check=True)
    cli = ["dotnet", cli_project / "bin/Release/net10.0/UniBench.Cli.dll"]
    options = ["--project", project, "--editor-version", version, "--backend", "mono"]
    editor = json.loads(subprocess.check_output([*cli, "doctor", *options]))["editorPath"]
    runs = []
    for variant in ("Release", "Checked"):
        directory = output / variant
        directory.mkdir()
        subprocess.run([editor, "-batchmode", "-nographics", "-quit", "-projectPath", project,
                        "-executeMethod", "SetVariant." + variant, "-logFile", directory / "settings.log"],
                       check=True, timeout=600)
        result = subprocess.check_output([*cli, "run", *options, "--case", "test/managed-variant", "--headless",
                                          "--allocations", "--launches", "1", "--batches", "5", "--target-ms", "2",
                                          "--warmup-ms", "30", "--out", directory], encoding="utf-8")
        path = Path(result.splitlines()[0])
        runs.append(path)
        run = read(path)
        timing = run["trials"][0]["data"]
        counting = run["allocations"]["launch"]["data"]
        for data in (timing, counting):
            player = data["player"]
            assert player["buildSettings"]["managedCodeVariant"] == variant and player["scripts"] == "release", player
            assert all(b["lastResult"] == ("64" if variant == "Checked" else "0") for b in data["measured"])
        assert not timing["player"]["development"] and counting["player"]["development"]
        per_call = min(b["allocatedBytes"] / b["invocations"] for b in counting["measured"])
        assert (per_call >= 64 if variant == "Checked" else per_call == 0), per_call
        replay = subprocess.check_output([*cli, "report", path], encoding="utf-8")
        assert f"C# optimizations on, managed code variant {variant}" in replay
    for extra, code, verdict in (([], 1, "incompatible"), (["--allow-change", "managedCodeVariant"], 3, "descriptive")):
        result = subprocess.run([*cli, "compare", *runs, "--format", "json", "--ci", *extra], capture_output=True)
        assert result.returncode == code and json.loads(result.stdout)["verdict"] == verdict, (result.stdout, result.stderr)
    print("Release and Checked player builds, allocation counts, comparison and replay passed.")


if __name__ == "__main__":
    main()
