"""Reads real modules from the pinned commit and assigns them to sets, before any question exists."""

import hashlib
import io
import random
import re
import subprocess
import tarfile
from collections import Counter, defaultdict
from dataclasses import dataclass

from . import app, settings

SKETCH_SIZE = 128
MIN_HOSTS = 5

_COMMENT = re.compile(r"//[^\n]*|/\*.*?\*/", re.DOTALL)
_WORD = re.compile(r"\w+|[^\w\s]")
_TYPE = re.compile(
    r"^(?:public|internal)\s+(?P<modifiers>(?:(?:static|sealed|abstract|partial|readonly)\s+)*)"
    r"(?P<kind>class|struct|interface)\s+(?P<name>\w+)",
    re.MULTILINE,
)


@dataclass(frozen=True)
class Host:
    """A real type that can take an added value: the only top-level type in its file, with a body, in one file."""

    name: str
    path: str
    kind: str


@dataclass(frozen=True)
class Module:
    """The C# files directly inside one folder, keyed by path from the repository root."""

    path: str
    files: dict[str, str]
    hosts: tuple[Host, ...]


@dataclass(frozen=True)
class Group:
    """Four modules that are always tested together."""

    name: str
    set_name: str
    purpose: str
    modules: tuple[Module, ...]


def read_snapshot(commit: str = settings.SNAPSHOT) -> dict[str, str]:
    """Reads production C# files from the commit in one process, without touching the working tree."""
    archive = subprocess.run(
        ["git", "-C", str(settings.REPO_ROOT), "archive", "--format=tar", commit, "src/Content"],
        capture_output=True, check=True, creationflags=app.NO_WINDOW,
    ).stdout
    files = {}
    with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
        for member in tar:
            if member.isfile() and _is_production(member.name):
                text = tar.extractfile(member).read().decode("utf-8-sig")
                files[member.name] = text.replace("\r\n", "\n")
    return files


def _is_production(path: str) -> bool:
    return (
        path.endswith(".cs")
        and not path.endswith(".Designer.cs")
        and "/Tests/" not in path
        and "/Migrations/" not in path
    )


def find_modules(files: dict[str, str]) -> list[Module]:
    """Folders of a suitable size that hold enough types to add values to."""
    folders = defaultdict(dict)
    for path, text in files.items():
        folders[path.rsplit("/", 1)[0]][path] = text

    declared = Counter(m["name"] for text in files.values() for m in _TYPE.finditer(text))
    modules = []
    for folder in sorted(folders):
        contents = dict(sorted(folders[folder].items()))
        if settings.MIN_FILES <= len(contents) <= settings.MAX_FILES:
            hosts = tuple(_hosts(contents, declared))
            if len(hosts) >= MIN_HOSTS:
                modules.append(Module(folder, contents, hosts))
    return modules


def _hosts(files: dict[str, str], declared: Counter):
    for path, text in files.items():
        found = list(_TYPE.finditer(text))
        if len(found) != 1 or declared[found[0]["name"]] != 1 or "partial" in found[0]["modifiers"]:
            continue
        if body_start(text, found[0]["name"]) is not None:
            yield Host(found[0]["name"], path, found[0]["kind"])


def body_start(text: str, type_name: str) -> int | None:
    """Index just after the newline that follows the type's opening brace, or None if it has no ordinary body."""
    for match in _TYPE.finditer(text):
        if match["name"] == type_name:
            opening = re.compile(r"^\{[ \t]*\n", re.MULTILINE).search(text, match.end())
            ended = text.find(";\n", match.end())
            if opening and (ended == -1 or opening.start() < ended):
                return opening.end()
    return None


def sketch(text: str) -> frozenset[int]:
    """A fixed-size fingerprint of a file's five-word sequences, ignoring comments and spacing."""
    words = _WORD.findall(_COMMENT.sub(" ", text))
    shingles = {" ".join(words[i:i + 5]) for i in range(max(1, len(words) - 4))}
    hashes = (int.from_bytes(hashlib.blake2b(s.encode(), digest_size=8).digest(), "big") for s in shingles)
    return frozenset(sorted(hashes)[:SKETCH_SIZE])


def similarity(left: frozenset[int], right: frozenset[int]) -> float:
    """Estimated overlap of two fingerprinted files, from 0 to 1."""
    shared = left & right
    if not shared:
        return 0.0
    smallest = sorted(left | right)[:SKETCH_SIZE]
    return len(shared.intersection(smallest)) / len(smallest)


def choose_modules(modules: list[Module], count: int, rng: random.Random) -> list[Module]:
    """Picks modules in random order, leaving out any with a file that nearly matches one already chosen."""
    order = list(modules)
    rng.shuffle(order)
    chosen, seen = [], []
    for module in order:
        sketches = [sketch(text) for text in module.files.values()]
        if any(similarity(a, b) >= settings.NEAR_DUPLICATE for a in sketches for b in seen):
            continue
        chosen.append(module)
        seen.extend(sketches)
        if len(chosen) == count:
            return chosen
    raise ValueError(f"Only {len(chosen)} distinct modules are available; the design needs {count}.")


def plan_groups() -> list[tuple[str, str]]:
    """The (set, purpose) of every group, in assignment order."""
    size = settings.MODULES_PER_GROUP
    groups = []
    for name, modules in settings.QUESTION_MODULES.items():
        groups += [(name, "questions")] * (modules // size)
        groups += [(name, "safety")] * (settings.SAFETY_CASES[name] // settings.SAFETY_CASES_PER_GROUP)
    return groups


def assign(modules: list[Module], seed: str) -> list[Group]:
    """Assigns distinct modules to every group. Takes no question data, so questions cannot influence it."""
    size = settings.MODULES_PER_GROUP
    plan = plan_groups()
    chosen = choose_modules(modules, len(plan) * size, random.Random(f"{seed}:assignment"))
    numbers, groups = Counter(), []
    for index, (set_name, purpose) in enumerate(plan):
        numbers[set_name, purpose] += 1
        members = tuple(chosen[index * size:(index + 1) * size])
        if sum(len(m.files) for m in members) > settings.MAX_GROUP_FILES:
            raise ValueError("A group holds too many files.")
        groups.append(Group(f"{set_name}-{purpose}-{numbers[set_name, purpose]}", set_name, purpose, members))
    return groups
