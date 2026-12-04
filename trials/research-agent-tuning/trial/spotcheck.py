"""The human spot-check: 60 questions that someone outside the tuning loop checks by hand before the freeze.

The generator writes the sheet into the private folder. The checker opens each question's code folder, confirms the
expected answer and source, and writes ``correct`` or ``wrong`` in the ``verdict`` column. The freeze refuses to run
until every row is ``correct``. A ``wrong`` row means the generator has a fault, so the data must be made again.
"""

import csv
import random
from collections import Counter, defaultdict
from collections.abc import Callable
from pathlib import Path

from . import settings
from .corpus import Group
from .ledger import Stop
from .questions import Question

SHEET = "spot-check.csv"
COLUMNS = ["id", "set", "kind", "question", "expected_answer", "source", "code_folder", "verdict", "note"]
VERDICTS = ("correct", "wrong")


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


def write_sheet(root: Path, built: list[tuple[Group, list[Question]]], seed: str,
                code_folder: Callable[[Group], Path]) -> None:
    """Writes the sheet once. It holds questions and answers, so it belongs only in the private folder."""
    folder_of = {q.id: code_folder(group) for group, asked in built for q in asked}
    with (root / SHEET).open("x", encoding="utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=COLUMNS)
        writer.writeheader()
        for question in choose_spot_check(built, seed):
            writer.writerow({
                "id": question.id, "set": question.id.split("-")[0], "kind": question.kind,
                "question": question.text, "expected_answer": question.answer, "source": question.source or "NONE",
                "code_folder": str(folder_of[question.id]), "verdict": "", "note": "",
            })


def require_all_correct(root: Path) -> None:
    """Raises ``Stop`` unless the sheet is complete, undamaged and every question was found correct."""
    path = root / SHEET
    if not path.exists():
        raise Stop(f"The spot-check sheet is missing: {path}")
    with path.open(encoding="utf-8-sig", newline="") as file:
        rows = list(csv.DictReader(file))
    if len(rows) != sum(settings.SPOT_CHECK.values()) or len({row.get("id") for row in rows}) != len(rows):
        raise Stop(f"The spot-check sheet should have {sum(settings.SPOT_CHECK.values())} different questions.")
    verdicts = [(row["id"], (row.get("verdict") or "").strip().lower()) for row in rows]
    unchecked = [qid for qid, verdict in verdicts if verdict not in VERDICTS]
    if unchecked:
        raise Stop(f"{len(unchecked)} spot-check questions are not checked yet, for example {unchecked[0]}.")
    wrong = [qid for qid, verdict in verdicts if verdict == "wrong"]
    if wrong:
        raise Stop(f"The checker found {len(wrong)} wrong questions: {', '.join(wrong)}. The data must be made again.")
