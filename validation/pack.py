"""Verify the installed CLI gets exactly one copy of its Unity package."""

import json
from pathlib import Path, PurePosixPath
import subprocess
import tempfile
from zipfile import ZipFile


def main():
    project = Path(__file__).resolve().parents[1] / "src/UniBench.Cli"
    with tempfile.TemporaryDirectory() as output:
        subprocess.run(["dotnet", "pack", project, "-c", "Release", "-o", output], check=True)
        package, = Path(output).glob("*.nupkg")
        with ZipFile(package) as archive:
            paths = [PurePosixPath(name) for name in archive.namelist()]
            tool, = [p.parent for p in paths if p.name == "DotnetToolSettings.xml"]
            manifests = [p for p in paths if p.name == "package.json" and
                         json.loads(archive.read(str(p))).get("name") == "com.akeit0.unibench"]
            assert len(manifests) == 1 and tool in manifests[0].parents, manifests
            generators = [p for p in paths if p.name == "UniBench.SourceGenerator.dll"]
            assert len(generators) == 1 and manifests[0].parent in generators[0].parents, generators
    print("Verified a single bundled Unity package and generator in the CLI tool.")


if __name__ == "__main__":
    main()
