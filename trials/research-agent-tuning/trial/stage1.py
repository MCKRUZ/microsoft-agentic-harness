"""Runs Stage 1: is there room to improve? Run: py -m trial.stage1 --paid

In order: the original instructions on the training questions (one pass), the one-shot rewrite from those results, the
three simple versions on development (three passes), then the comparator's repeat run on the development questions.
That is 630 cases and one rewrite. A rejected rewrite is dropped, leaving 480 cases and two simple versions. The
registered stop rules (``analysis.stage1``) then decide whether tuning starts.

There is no free rehearsal: the rewrite needs the frozen container and the coding agent's key. Stage 0 rehearses the
unit plumbing on Echo. Every finished unit is saved and never run again, so an interrupted run resumes where it stopped.
Output is counts only, never questions or answers.
"""

import argparse
import json
import shutil
import sys
from pathlib import Path

from . import analysis, app, candidate, freeze, generate, rewrite, settings, stage, units
from .candidate import Rejected
from .ledger import Ledger, Stop
from .records import Case

STAGE = 1
ONE_SHOT = "one-shot"
REPEAT = "repeat"
TUNER_KEY_NAME = "TRIAL_TUNER_ANTHROPIC_KEY"
RESULT = Path("results") / "stage-1.json"
REJECTED = Path("rewrites") / "one-shot-rejected.txt"


def groups(root: Path, set_name: str, purpose: str | None = None) -> list[str]:
    """The generated groups of a set, in name order. ``purpose`` keeps only question or safety groups."""
    prefix = f"{set_name}-{purpose}-" if purpose else f"{set_name}-"
    names = sorted(p.stem for p in (root / generate.area(set_name) / "datasets").glob(f"{prefix}*.yaml"))
    if not names:
        raise Stop(f"No {set_name} data under {root}. Generate it first.")
    return names


def _datasets(root: Path, set_name: str) -> list[dict]:
    folder = root / generate.area(set_name) / "datasets"
    return [json.loads((folder / f"{name}.yaml").read_text(encoding="utf-8")) for name in groups(root, set_name)]


def _candidate(root: Path, name: str, bodies: candidate.Bodies, check) -> Path:
    """A candidate that passed ``check``. It gets its final name only after passing, so an existing one is checked."""
    folder = root / "candidates" / name
    if folder.exists():
        return folder  # The runner refuses it if its files changed after a unit ran with them.
    checking = root / "candidates" / f"checking-{name}"
    if checking.exists():
        shutil.rmtree(checking)  # Left by an interrupted check. Nothing has ever run with it.
    candidate.build(bodies, checking)
    check(checking)
    checking.rename(folder)
    return folder


def one_shot(root: Path, training: list[Case], rewriter, check) -> tuple[Path | None, str]:
    """The coding agent's single rewrite of the original, from training results only. Rewrites at most once.

    Returns the candidate and ``"used"``, or ``None`` and the reason when the rewrite was rejected. A rejected rewrite
    is dropped and Stage 1 goes on with the two simple versions (project owner, 2026-12-03). The reason is kept, so a
    rerun drops it again without paying for another rewrite.
    """
    folder, rejected_record = root / "candidates" / ONE_SHOT, root / REJECTED
    if folder.exists():
        return folder, "used"
    if rejected_record.exists():
        return None, f"rejected: {rejected_record.read_text(encoding='utf-8')}"
    work = root / "rewrites" / ONE_SHOT
    if work.exists():
        raise Stop(f"An earlier one-shot rewrite in {work} did not finish. Its spending is in the ledger. Decide what "
                   "to do with it before running Stage 1 again.")
    text = rewrite.feedback(_datasets(root, "training"), training)
    rewrite.prepare(work, candidate.original(), text)
    rewriter(work)
    try:
        bodies = rewrite.collect(work, text)
        candidate.check_text(bodies, candidate.original(), candidate.load_private_text(root, "open", "sealed"))
        return _candidate(root, ONE_SHOT, bodies, check), "used"
    except Rejected as rejected:
        with rejected_record.open("x", encoding="utf-8") as file:  # A rejection message never holds private text.
            file.write(str(rejected))
        return None, f"rejected: {rejected}"


def _run_all(runner, plan: list[units.Unit], built: dict[str, Path]) -> list[Case]:
    return [case for unit in plan for case in runner.run(unit, built[unit.version])]


def _save_once(root: Path, result: dict) -> None:
    """Writes the result. A finished result is never replaced, so a different one stops the stage."""
    path = root / RESULT
    if path.exists():
        if json.loads(path.read_text(encoding="utf-8")) != result:
            raise Stop(f"This result differs from the one already saved in {path}. Find out why before going on.")
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("x", encoding="utf-8") as file:
        json.dump(result, file, indent=2)


def run(root: Path, runner, rewriter, check) -> dict:
    """Runs Stage 1 with ``runner`` (units), ``rewriter(work)`` (the coding agent) and ``check(folder)`` (settings)."""
    generate.require_private(root)
    original = _candidate(root, "original", candidate.original(), check)
    training = _run_all(runner, units.plan(STAGE, ("original",), groups(root, "training"), passes=1),
                        {"original": original})

    one_shot_built, one_shot_status = one_shot(root, training, rewriter, check)
    try:
        built = {"original": original, "inlined": _candidate(root, "inlined", candidate.inlined(), check)}
    except Rejected as rejected:
        raise Stop(f"The inlined version was rejected: {rejected}") from None
    if one_shot_built is not None:
        built[ONE_SHOT] = one_shot_built
    versions = tuple(version for version in analysis.SIMPLEST_FIRST if version in built)
    development = _run_all(runner, units.plan(STAGE, versions, groups(root, "development")), built)

    comparator = analysis.choose_comparator(development, versions)
    repeat = _run_all(runner, units.plan(STAGE, (REPEAT,), groups(root, "development", "questions")),
                      {REPEAT: built[comparator]})

    decided = analysis.stage1(development, repeat, training, versions)
    result = {"outcome": decided.outcome, "reasons": list(decided.reasons), "one_shot": one_shot_status,
              **decided.numbers}
    _save_once(root, result)
    return result


def _scratch(root: Path, name: str) -> Path:
    base = root / "checks" / f"stage-{STAGE}"
    return base / f"{name}-{len(list(base.glob(f'{name}-*'))) + 1}"


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Runs Stage 1 of the research-agent tuning trial (costs money).")
    parser.add_argument("--paid", action="store_true", help="call Claude and the coding agent (costs money)")
    parser.add_argument("--root", type=Path, default=settings.PRIVATE_ROOT, help="private data folder")
    options = parser.parse_args(argv)
    if not options.paid:
        print("Stage 1 has no free rehearsal: its rewrite needs the frozen container and the coding agent's key. "
              "Add --paid only after the project owner has approved Stage 1.")
        return 2
    root = options.root
    try:
        image = freeze.verify(root)
        ledger = Ledger(root / "ledger.jsonl")
        model = app.Model(settings.TARGET_CLIENT, key=stage.vault_key())
        tuner_key = stage.vault_key(TUNER_KEY_NAME)
        original = _candidate(root, "original", candidate.original(), lambda folder: None)  # It is the reference.
        reference = candidate.load_settings(original, _scratch(root, "original"))
        result = run(root, units.Runner(root, app.BUILD, model, ledger),
                     lambda work: rewrite.run(work, image, ONE_SHOT, tuner_key, ledger),
                     lambda folder: candidate.check_settings(folder, reference, _scratch(root, folder.name)))
    except Stop as stop:
        print(f"Stopped: {stop}")
        return 2
    for name, value in result.items():
        print(f"{name}: {value}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
