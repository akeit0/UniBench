"""Check release metadata and the Unity package bundled in the CLI tool."""

import json
from pathlib import Path, PurePosixPath
import subprocess
import tempfile
from xml.etree import ElementTree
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
            version = json.loads(archive.read(str(manifests[0])))["version"]
            metadata = ElementTree.fromstring(archive.read("UniBench.Cli.nuspec")).find("{*}metadata")
            assert metadata.findtext("{*}version") == version
            assert metadata.find("{*}repository").get("url") == "https://github.com/akeit0/UniBench"
            assert not any(p.suffix.lower() == ".pdb" for p in paths), "Tool includes local debug symbols"
            for name in ("Perfolizer.dll", "Pragmastat.dll"):
                assert [p for p in paths if p.name == name] == [tool / name], name
            assert PurePosixPath("THIRD-PARTY-NOTICES.md") in paths
            generators = [p for p in paths if p.name == "UniBench.SourceGenerator.dll"]
            assert len(generators) == 1 and manifests[0].parent in generators[0].parents, generators
    print("Verified CLI release metadata, symbols, bundled Unity package and generator.")


if __name__ == "__main__":
    main()
