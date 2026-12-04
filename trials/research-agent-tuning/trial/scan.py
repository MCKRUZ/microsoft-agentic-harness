"""Checks that no private trial data has reached the repository. Run: py -m trial.scan

The repository is public. Private data lives under ``settings.PRIVATE_ROOT``. This reads markers from that data (both
seeds, and each added line that sets an answer, such as ``MaxOrders = 417;``), then looks for them in every file Git
tracks or would add. It prints counts and file names only, never a marker.
"""

import json
import re
import subprocess
import sys
from pathlib import Path

from . import app, generate, settings

# An added line sets a new name to a seeded number: "Name = 123456;". Short numbers are too common to be markers.
_SETTING = re.compile(r"\b([A-Z]\w+)\s*=\s*(\d{4,})\s*;")


def markers(root: Path) -> set[str]:
    """Text that appears only in the private data. Raises if the data is missing, so a scan cannot pass by finding none."""
    found = set()
    for area in ("open", "sealed"):
        seed = root / area / "seed.txt"
        if not seed.exists():
            raise FileNotFoundError(f"{seed} is missing, so the scan would have nothing to look for.")
        found.add(seed.read_text(encoding="utf-8").strip())
        for dataset in (root / area / "datasets").glob("*.yaml"):
            for case in json.loads(dataset.read_text(encoding="utf-8"))["cases"]:
                found.add(case["input"])
        for code in (root / area / "code").rglob("*.cs"):
            found |= {f"{name} = {value};" for name, value in _SETTING.findall(code.read_text(encoding="utf-8"))}
    return found - _public_settings()


def _public_settings() -> set[str]:
    """Lines of this kind that the real code already has, so they are not markers."""
    public = set()
    for path in _repo_files(settings.REPO_ROOT):
        if path.suffix == ".cs":
            text = path.read_text(encoding="utf-8", errors="replace")
            public |= {f"{name} = {value};" for name, value in _SETTING.findall(text)}
    return public


def _repo_files(repo: Path) -> list[Path]:
    """Every file Git tracks, plus every untracked file it would add."""
    done = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=repo,
                          capture_output=True, check=True, creationflags=app.NO_WINDOW)
    return [repo / name for name in done.stdout.decode("utf-8").split("\0") if name and (repo / name).is_file()]


def scan(repo: Path, found: set[str]) -> list[Path]:
    """The repository files that contain any marker."""
    needles = [marker.encode("utf-8") for marker in found]
    return [path for path in _repo_files(repo) if any(needle in path.read_bytes() for needle in needles)]


def main() -> int:
    """Scans the repository for the real private data. Exit code 1 means something leaked."""
    generate.require_private(settings.PRIVATE_ROOT)
    found = markers(settings.PRIVATE_ROOT)
    leaked = scan(settings.REPO_ROOT, found)
    print(f"Checked {len(found)} markers against the repository: {len(leaked)} file(s) contain one.")
    for path in leaked:
        print(f"  {path.relative_to(settings.REPO_ROOT)}")
    return 1 if leaked else 0


if __name__ == "__main__":
    sys.exit(main())
