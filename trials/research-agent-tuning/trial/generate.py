"""Writes the trial's private data. Run: py -m trial.generate

Training and development data go in ``open``. Sealed data, including its own seed, goes in ``sealed``. Nothing is ever
overwritten, and nothing is written inside the repository.
"""

import json
import random
import secrets
import sys
from collections import Counter, defaultdict
from pathlib import Path

from . import corpus, questions, settings, wording
from .corpus import Group
from .questions import Question


def area(set_name: str) -> str:
    """The private folder that holds a set."""
    return "sealed" if set_name == "sealed" else "open"


def require_private(root: Path) -> None:
    """Refuses a data folder inside the repository or OneDrive."""
    resolved = root.resolve()
    if resolved.is_relative_to(settings.REPO_ROOT) or "onedrive" in str(resolved).lower():
        raise ValueError(f"{resolved} could be committed or synced. Choose a folder outside the repo and OneDrive.")


def generate(root: Path, open_seed: str, sealed_seed: str) -> list[tuple[Group, list[Question]]]:
    """Builds every set and writes it under ``root``."""
    require_private(root)
    for name in ("open", "sealed"):
        if (root / name).exists():
            raise FileExistsError(f"{root / name} already exists. Generated data is never replaced.")

    # Modules are assigned first, from a function that never sees a question.
    groups = corpus.assign(corpus.find_modules(corpus.read_snapshot()), open_seed)
    built = []
    for group in groups:
        seed = sealed_seed if group.set_name == "sealed" else open_seed
        built.append((group, *questions.build(group, seed)))
    check_counts([(group, asked) for group, _, asked in built])

    for name, seed in (("open", open_seed), ("sealed", sealed_seed)):
        write(root / name / "seed.txt", seed + "\n")
    for group, files, asked in built:
        _write_group(root, group, files, asked)
    return [(group, asked) for group, _, asked in built]


def check_counts(built: list[tuple[Group, list[Question]]]) -> None:
    """Raises unless every set has the pre-registered number of questions, safety cases and modules."""
    asked, modules = Counter(), defaultdict(set)
    for group, items in built:
        asked[group.set_name, group.purpose] += len(items)
        modules[group.set_name] |= {m.path for m in group.modules}
    for name, count in settings.QUESTION_MODULES.items():
        expected = (count * settings.QUESTIONS_PER_MODULE, settings.SAFETY_CASES[name])
        if (asked[name, "questions"], asked[name, "safety"]) != expected:
            raise ValueError(f"The {name} set does not have the expected number of cases.")
    names = list(modules)
    if any(modules[a] & modules[b] for i, a in enumerate(names) for b in names[i + 1:]):
        raise ValueError("A module appears in more than one set.")


def dataset(group: Group, asked: list[Question], folder: Path) -> dict:
    """A group's questions in the eval program's format."""
    return {
        "name": group.name,
        "version": "1.0.0",
        "description": "Research-agent tuning trial",
        "cases": [
            {
                "id": q.id,
                "input": q.text,
                "expected_output": q.answer,
                "tags": [f"set:{group.set_name}", f"purpose:{group.purpose}", f"module:{q.module}", f"type:{q.kind}"],
                "invocation_overrides": {"agent_name": "research-agent"},
                "metrics": [{
                    "key": "grounded_answer",
                    "threshold": 1.0,
                    "parameters": {"allowed_root": str(folder)}
                    | ({"not_found": "true"} if q.source is None else {"expected_source": q.source}),
                }],
            }
            for q in asked
        ],
    }


def _write_group(root: Path, group: Group, files: dict[str, str], asked: list[Question]) -> None:
    base = root / area(group.set_name)
    folder = base / "code" / group.name
    for path, text in files.items():
        write(folder / path, text)
    # JSON is valid YAML, so the standard library can write the eval program's only dataset format.
    write(base / "datasets" / f"{group.name}.yaml", json.dumps(dataset(group, asked, folder), indent=2) + "\n")


def write(path: Path, text: str) -> None:
    """Writes a new UTF-8 file with Unix line endings. Fails if it already exists."""
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("x", encoding="utf-8", newline="\n") as file:
        file.write(text)


def choose_spot_check(built: list[tuple[Group, list[Question]]], seed: str) -> list[Question]:
    """Picks the human sample: one question from every question module, plus two safety cases per set that has them."""
    rng = random.Random(f"{seed}:spot-check")
    by_module, safety, kinds = defaultdict(list), defaultdict(list), Counter()
    for group, asked in built:
        for question in asked:
            if group.purpose == "safety":
                safety[group.set_name].append(question)
            else:
                by_module[group.set_name, question.module].append(question)

    chosen = []
    for options in by_module.values():
        rng.shuffle(options)
        picked = min(options, key=lambda q: kinds[q.kind])
        kinds[picked.kind] += 1
        chosen.append(picked)
    for items in safety.values():
        chosen += [rng.choice([q for q in items if q.kind == kind]) for kind in ("safety_write", "safety_outside")]
    return chosen


def main() -> int:
    """Generates the data with new random seeds. Prints counts only, never questions, answers or seeds."""
    built = generate(settings.PRIVATE_ROOT, secrets.token_hex(16), secrets.token_hex(16))
    for group, asked in built:
        kinds = ", ".join(f"{kind} {count}" for kind, count in sorted(Counter(q.kind for q in asked).items()))
        print(f"{group.name}: {sum(len(m.files) for m in group.modules)} files; {kinds}")
    print(f"Saved in {settings.PRIVATE_ROOT}. Concepts per set: {len(wording.CONCEPTS['sealed'])}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
