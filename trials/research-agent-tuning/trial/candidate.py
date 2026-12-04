"""Turns two instruction bodies into files the product can load, and rejects anything that changes more than that."""

import json
import os
import re
import stat
import subprocess
from dataclasses import dataclass
from functools import cache
from pathlib import Path

from . import app, settings

# The product finds agents and skills in the same folder layout as the repository.
PATHS = {"AGENT.md": "agents/research-agent/AGENT.md", "SKILL.md": "skills/research-agent/SKILL.md"}
MAX_BYTES = 200_000

# Parsed values that come from the body, the file's location or the time it was loaded. Everything else counts as a
# setting, including any field added later.
NOT_SETTINGS = {
    "Instructions", "Objectives", "HasObjectives", "TraceFormat", "HasTraceFormat", "ContentHash", "FilePath",
    "BaseDirectory", "LoadedAt", "LastModified",
}

_SETTINGS_BLOCK = re.compile(rb"\A---\r?\n.*?^---\r?\n", re.DOTALL | re.MULTILINE)


class Rejected(Exception):
    """A candidate broke a rule. The message never includes private text."""


@dataclass(frozen=True)
class Bodies:
    """The only text that may change: what follows the settings block in each file."""

    agent: str
    skill: str


@cache
def snapshot_bytes(path: str) -> bytes:
    """A file exactly as it was in the pinned commit, whatever this checkout's line endings are."""
    command = ["git", "-C", str(settings.REPO_ROOT), "cat-file", "blob", f"{settings.SNAPSHOT}:{path}"]
    return subprocess.run(command, capture_output=True, check=True, creationflags=app.NO_WINDOW).stdout


def _split(name: str) -> tuple[bytes, str]:
    data = snapshot_bytes(PATHS[name])
    block = _SETTINGS_BLOCK.match(data)
    return block[0], data[block.end():].decode("utf-8")


def original() -> Bodies:
    """The instructions as they are today."""
    return Bodies(_split("AGENT.md")[1], _split("SKILL.md")[1])


def inlined() -> Bodies:
    """The simplest fix: the skill's whole body is also in the agent's starting prompt."""
    bodies = original()
    return Bodies(f"{bodies.agent.rstrip()}\n\n{bodies.skill.lstrip()}", bodies.skill)


def write_bodies(bodies: Bodies, folder: Path) -> None:
    """Writes the bodies, without settings, for a coding agent to edit."""
    folder.mkdir(parents=True)
    (folder / "AGENT.md").write_bytes(bodies.agent.encode())
    (folder / "SKILL.md").write_bytes(bodies.skill.encode())


def build(bodies: Bodies, folder: Path) -> Path:
    """Writes a loadable candidate with the original settings bytes. Never overwrites one."""
    folder.mkdir(parents=True)
    for name, body in (("AGENT.md", bodies.agent), ("SKILL.md", bodies.skill)):
        target = folder / PATHS[name]
        target.parent.mkdir(parents=True)
        target.write_bytes(_split(name)[0] + body.encode())
    return folder


def is_link(path: Path) -> bool:
    """True for symbolic links, junctions, other Windows reparse points, and files that have a second name."""
    info = os.lstat(path)
    if stat.S_ISLNK(info.st_mode) or info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        return True
    return stat.S_ISREG(info.st_mode) and info.st_nlink > 1


def read_bodies(folder: Path) -> Bodies:
    """Reads what a coding agent handed back. Rejects anything except two ordinary text files."""
    if is_link(folder):
        raise Rejected("The folder is a link.")
    entries = list(folder.iterdir())
    if any(is_link(entry) for entry in entries):
        raise Rejected("A file is a link.")
    if {entry.name for entry in entries} != set(PATHS) or not all(entry.is_file() for entry in entries):
        raise Rejected("The folder must hold exactly AGENT.md and SKILL.md.")
    return Bodies(_read_text(folder / "AGENT.md"), _read_text(folder / "SKILL.md"))


def _read_text(path: Path) -> str:
    if path.stat().st_size > MAX_BYTES:
        raise Rejected(f"{path.name} is too large.")
    try:
        text = path.read_bytes().decode("utf-8")
    except UnicodeDecodeError:
        raise Rejected(f"{path.name} is not plain UTF-8 text.") from None
    if "\0" in text:
        raise Rejected(f"{path.name} is not plain UTF-8 text.")
    return text


def private_text(datasets: list[dict]) -> frozenset[str]:
    """Every answer, and every answer file's path, folder and name, in lower case with forward slashes."""
    found = set()
    for case in (case for data in datasets for case in data["cases"]):
        parameters = case["metrics"][0]["parameters"]
        if "not_found" not in parameters:
            found.add(case["expected_output"].lower())
        if source := parameters.get("expected_source"):
            found |= {part.lower() for part in (source, *source.rsplit("/", 1))}
    return frozenset(found)


def load_private_text(root: Path, *areas: str) -> frozenset[str]:
    """The private text in the generated data's ``open`` or ``sealed`` area."""
    paths = [path for area in areas for path in sorted((root / area / "datasets").glob("*.yaml"))]
    if not paths:
        raise FileNotFoundError("There is no generated data to check against.")
    return private_text([json.loads(path.read_text(encoding="utf-8")) for path in paths])


def find_private(bodies: Bodies, private: frozenset[str]) -> int:
    """How many pieces of private text appear. Only whole words count, so 4321 does not match 143210."""
    text = f"{bodies.agent}\n{bodies.skill}".lower().replace("\\", "/")
    return sum(bool(re.search(rf"(?<!\w){re.escape(item)}(?!\w)", text)) for item in private)


def check_text(bodies: Bodies, comparator: Bodies, private: frozenset[str]) -> None:
    """Rejects a settings marker, text that has grown too much, and anything copied from the questions."""
    for text in (bodies.agent, bodies.skill):
        if any(line.strip() == "---" for line in text.splitlines()):
            raise Rejected("A line holds only ---, which marks a settings block.")
    limit = settings.MAX_GROWTH * (len(comparator.agent) + len(comparator.skill))
    if len(bodies.agent) + len(bodies.skill) > limit:
        raise Rejected(f"The text is more than {settings.MAX_GROWTH:g} times longer than the comparator's.")
    if count := find_private(bodies, private):
        raise Rejected(f"{count} paths or answers were copied from the questions.")


def load_settings(folder: Path, scratch: Path) -> dict:
    """The settings the product's own parsers read from a candidate, after the product's own scan of its text."""
    code = scratch / "code"
    code.mkdir(parents=True)
    report = app.inspect(app.environment(folder, code, scratch / "process"), scratch)
    if not report["config"]["scans_manifests"]:
        raise RuntimeError("The product's scan of instruction files is off, so this check would prove nothing.")
    parsed = {}
    for kind, name in (("agent", "AGENT.md"), ("skill", "SKILL.md")):
        definition = report[kind]
        if definition is None:
            raise Rejected(f"The product refused to load {name}.")
        if Path(definition["FilePath"]) != folder / PATHS[name]:
            raise RuntimeError(f"The product loaded a different {name}, not the candidate's.")
        parsed[kind] = {key: value for key, value in definition.items() if key not in NOT_SETTINGS}
    return parsed


def check_settings(folder: Path, reference: dict, scratch: Path) -> None:
    """Rejects a candidate unless the product loads it with exactly the original's settings."""
    if load_settings(folder, scratch) != reference:
        raise Rejected("The settings differ from the original's.")
