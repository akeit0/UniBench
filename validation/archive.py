"""Read and author UniBench run fixtures with independent trial records."""
import hashlib
import json
import os
from pathlib import Path

SCHEMA = 14


def archive_path(path):
    if os.name != "nt":
        return Path(path)
    # Normalize before adding the extended-length prefix, which disables .. resolution.
    path = os.path.abspath(path)
    if path.startswith("\\\\?\\"):
        return Path(path)
    if path.startswith("\\\\"):
        return Path("\\\\?\\UNC\\" + path[2:])
    return Path("\\\\?\\" + path)


def read(path):
    path = archive_path(path)
    header = json.loads(path.read_bytes())
    if header.get("type") in ("steady-state-run", "startup-run"):
        directory = Path(str(path) + ".trials")
        assert directory.is_dir(), directory
        header["trials"] = []
        for index, file in enumerate(sorted(directory.glob("*.json")), 1):
            assert file.name == f"{index:08}.json"
            trial = json.loads(file.read_bytes())
            data = trial.get("data") or trial
            if "definition" in data:
                digest = data.pop("definition")
                raw = (directory / (digest + ".context")).read_bytes()
                assert hashlib.sha256(raw).hexdigest() == digest
                data.update(json.loads(raw))
            header["trials"].append(trial)
    return header


def write(path, value):
    path = archive_path(path)
    value = dict(value)
    if "trials" in value:
        directory = Path(str(path) + ".trials")
        directory.mkdir(exist_ok=True)
        for file in directory.glob("*.json"):
            file.unlink()
        for index, source in enumerate(value.pop("trials"), 1):
            trial = dict(source)
            if trial.get("data"):
                trial["data"] = dict(trial["data"])
            data = trial.get("data") or trial
            if data.get("player") is not None:
                definition = {k: data.pop(k) for k in ("player", "cases") if k in data}
                raw = json.dumps(definition).encode()
                digest = hashlib.sha256(raw).hexdigest()
                (directory / (digest + ".context")).write_bytes(raw)
                data["definition"] = digest
            (directory / f"{index:08}.json").write_text(json.dumps(trial))
    path.write_text(json.dumps(value), encoding="utf-8")
