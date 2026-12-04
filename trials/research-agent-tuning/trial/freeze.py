"""Freezes the trial before Stage 1. Run: py -m trial.freeze --image sha256:<id>

It records a SHA-256 hash of the pre-registration, the trial's code and Docker files, every file of the built program
the trial runs, every generated data file and the human spot-check, plus the coding agent's Docker image ID. It refuses
until the data is finished and every spot-check question is marked correct. Every later stage calls ``verify``, which
stops the trial if anything changed. The record is written once and never replaced.
"""

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path

from . import app, generate, settings, spotcheck
from .ledger import Stop

RECORD = "freeze.json"
_IMAGE = re.compile(r"sha256:[0-9a-f]{64}")
# Left in the program folder by a run that did not have its own data folder. A frozen program must not carry state.
_LEFTOVERS = re.compile(r"(^|/)(data|workspace|\.agent-[^/]*)/|\.db(-[^/]*)?$")


def trial_files() -> dict[str, Path]:
    """The trial's own fixed files: the plan, its code and its Docker files. The README and tests can still change."""
    found = {"trial/PREREGISTRATION.md": app.TRIAL_ROOT / "PREREGISTRATION.md"}
    for folder, pattern in (("trial", "*.py"), ("docker", "*"), ("inspector", "*.cs"), ("inspector", "*.csproj")):
        for path in sorted((app.TRIAL_ROOT / folder).glob(pattern)):
            if path.is_file():
                found[f"trial/{path.relative_to(app.TRIAL_ROOT).as_posix()}"] = path
    return found


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _tree(prefix: str, folder: Path) -> dict[str, Path]:
    return {f"{prefix}/{p.relative_to(folder).as_posix()}": p for p in sorted(folder.rglob("*")) if p.is_file()}


def snapshot(root: Path, program: Path) -> dict[str, str]:
    """The hash of every fixed file, by a stable name."""
    files = {**trial_files(), **_tree("program", program), f"data/{spotcheck.SHEET}": root / spotcheck.SHEET}
    for area in ("open", "sealed"):
        files |= _tree(f"data/{area}", root / area)
    return {name: _sha256(path) for name, path in sorted(files.items())}


def freeze(root: Path, image: str, program: Path = app.BUILD) -> dict:
    """Checks everything the freeze needs, then writes the record. Returns it."""
    generate.require_private(root)
    if not _IMAGE.fullmatch(image):
        raise ValueError("Give the coding agent's Docker image by its full ID, sha256: and 64 hex digits.")
    if not all((root / area / "seed.txt").exists() for area in ("open", "sealed")):
        raise Stop("The generated data is not finished: a seed file is missing.")
    spotcheck.require_all_correct(root)
    leftovers = [name for name in _tree("", program) if _LEFTOVERS.search(name)]
    if leftovers:
        raise Stop(f"The program folder is not a clean build: {len(leftovers)} leftover files, e.g. {leftovers[0]}.")
    record = {"image": image, "files": snapshot(root, program)}
    with (root / RECORD).open("x", encoding="utf-8") as file:
        json.dump(record, file, indent=2)
    return record


def verify(root: Path, program: Path = app.BUILD) -> str:
    """Stops unless every fixed file still matches the freeze. Returns the frozen image ID for the coding agent."""
    path = root / RECORD
    if not path.exists():
        raise Stop("The trial is not frozen yet. Run trial.freeze after the spot-check.")
    record = json.loads(path.read_text(encoding="utf-8"))
    now = snapshot(root, program)
    changed = sorted(name for name in record["files"].keys() | now.keys() if record["files"].get(name) != now.get(name))
    if changed:
        raise Stop(f"{len(changed)} files changed since the freeze, e.g. {', '.join(changed[:3])}.")
    return record["image"]


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Freezes the research-agent tuning trial before Stage 1.")
    parser.add_argument("--image", required=True, help="the coding agent's Docker image ID (sha256:...)")
    options = parser.parse_args(argv)
    try:
        record = freeze(settings.PRIVATE_ROOT, options.image)
    except Stop as stop:
        print(f"Stopped: {stop}")
        return 2
    print(f"Frozen: {len(record['files'])} files. Pre-registration SHA-256: {record['files']['trial/PREREGISTRATION.md']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
