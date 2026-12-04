"""Runs one unit at a time: one version, one pass and one module group. A finished unit is never run again."""

import hashlib
import json
import os
import random
import subprocess
from dataclasses import asdict, dataclass, replace
from pathlib import Path

from . import app, generate, lock, machine, records, settings
from .ledger import Ledger, Stop
from .records import Case

# How the provider's spending refusals are worded. A unit in which half the cases fail also stops, in case the wording
# changes.
SPENDING_WORDS = ("usage limit", "spend limit", "spending limit", "credit balance", "billing")


@dataclass(frozen=True)
class Unit:
    """The smallest piece of work that is run, saved and resumed."""

    stage: int
    version: str
    pass_number: int
    group: str

    @property
    def name(self) -> str:
        """A name that is also its folder under ``runs``."""
        return f"stage-{self.stage}/{self.version}/pass-{self.pass_number}/{self.group}"


def plan(stage: int, versions, groups, passes: int = settings.PASSES) -> list[Unit]:
    """Every unit, with the version order shuffled separately within each pass and group. Always the same shuffle."""
    rng = random.Random(f"order:{stage}:{','.join(versions)}")
    return [
        Unit(stage, version, number, group)
        for number in range(1, passes + 1)
        for group in groups
        for version in rng.sample(list(versions), len(versions))
    ]


def candidate_hash(candidate: Path) -> str:
    """One hash for all of a candidate's files and their names."""
    digest = hashlib.sha256()
    for path in sorted(p for p in candidate.rglob("*") if p.is_file()):
        digest.update(path.relative_to(candidate).as_posix().encode() + b"\0" + path.read_bytes() + b"\0")
    return digest.hexdigest()


@dataclass(frozen=True)
class Runner:
    """Runs units with the eval program in ``program``, and keeps everything under ``root``."""

    root: Path
    program: Path
    model: app.Model
    ledger: Ledger

    def run(self, unit: Unit, candidate: Path) -> list[Case]:
        """Returns the unit's results, running it only if it has not finished."""
        folder = self.root / "runs" / unit.name
        identity = candidate_hash(candidate)
        if (folder / "result.json").exists():
            return self._load(folder / "result.json", identity)

        set_name = unit.group.split("-")[0]
        base = self.root / generate.area(set_name)
        code, data = base / "code" / unit.group, base / "datasets" / f"{unit.group}.yaml"
        machine.check(self.root)
        lock.drop_privileges()
        lock.require_write_lock(code)

        earlier = sorted(folder.glob("attempt-*"))
        attempt = folder / f"attempt-{len(earlier) + 1}"
        cases = self._run_once(unit, candidate, code, data, attempt)
        if any(case.failed for case in cases):
            cases = self._retry(unit, candidate, code, data, attempt, cases)
        if earlier:
            cases = _add_interrupted(cases, earlier, unit)
        if candidate_hash(candidate) != identity:
            raise Stop(f"The candidate's files changed while {unit.name} was running.")
        _save(folder / "result.json", {"candidate": identity, "cases": [asdict(case) for case in cases]})
        return cases

    def _load(self, path: Path, identity: str) -> list[Case]:
        saved = json.loads(path.read_text(encoding="utf-8"))
        if saved["candidate"] != identity:
            raise Stop(f"{path.parent.name} was run with different instructions.")
        return [Case(**{**case, "flags": tuple(case["flags"])}) for case in saved["cases"]]

    def _retry(self, unit, candidate, code, data, attempt, cases) -> list[Case]:
        """Runs the failed cases once more, unchanged, unless so many failed that something else is wrong."""
        failed = {case.case_id for case in cases if case.failed}
        if len(failed) * 2 >= len(cases):
            raise Stop(f"Half or more of the cases in {unit.name} failed. Look in {attempt} before going on.")
        content = json.loads(data.read_text(encoding="utf-8"))
        content["cases"] = [case for case in content["cases"] if case["id"] in failed]
        retry = attempt / "retry"
        generate.write(attempt / "retry.yaml", json.dumps(content))
        return records.merge_retry(cases, self._run_once(unit, candidate, code, attempt / "retry.yaml", retry))

    def _run_once(self, unit, candidate, code, data, attempt: Path) -> list[Case]:
        expected = [case["id"] for case in json.loads(data.read_text(encoding="utf-8"))["cases"]]
        environment = app.environment(candidate, code, attempt / "process", self.model)
        (attempt / "work").mkdir()
        report = attempt / "report.json"
        command = [*app.launch(self.program, app.EVAL_PROGRAM), str(data), "--out", f"json:{report}",
                   "--repeats", "1", "--parallel", str(settings.PARALLEL)]

        reservation = self.ledger.reserve("target", unit.name, len(expected) * settings.CASE_ALLOWANCE)
        with (attempt / "output.txt").open("xb") as output:
            done = subprocess.run(command, env=environment, cwd=attempt / "work", stdin=subprocess.DEVNULL,
                                  stdout=output, stderr=subprocess.STDOUT, timeout=settings.UNIT_TIMEOUT_SECONDS,
                                  creationflags=app.NO_WINDOW)
        if done.returncode not in (0, 1) or not report.exists():
            raise Stop(f"The eval program stopped with code {done.returncode}. Look in {attempt}.")

        content = json.loads(report.read_text(encoding="utf-8"))
        cases = records.read_report(content, unit.version, unit.pass_number)
        if sorted(case.case_id for case in cases) != sorted(expected):
            raise Stop(f"{unit.name} did not report exactly its own cases.")
        self.ledger.settle(reservation, _cost(cases, content))
        _require_no_spending_refusal(content, (attempt / "output.txt").read_text("utf-8", "replace"), unit)
        return cases


def _cost(cases: list[Case], report: dict) -> float:
    """The higher of our own sum and the product's. Each failed case is charged its full allowance."""
    ours = sum(settings.CASE_ALLOWANCE if case.failed else case.cost for case in cases)
    return max(ours, sum(float(result.get("cost_usd") or 0) for result in report["results"]))


def _require_no_spending_refusal(report: dict, output: str, unit: Unit) -> None:
    errors = [str(result["error"]) for result in report["results"] if result.get("error")]
    if not errors:
        return
    text = "\n".join([*errors, output]).lower()
    if any(words in text for words in SPENDING_WORDS):
        raise Stop(f"The provider refused to spend more during {unit.name}. Nothing was retried.")


def _add_interrupted(cases: list[Case], earlier: list[Path], unit: Unit) -> list[Case]:
    """Makes every case unseen, because an unfinished attempt may hide one, and keeps any flag it did report."""
    flags = {}
    for report in (path for attempt in earlier for path in attempt.rglob("report.json")):
        for case in records.read_report(json.loads(report.read_text(encoding="utf-8")), unit.version, unit.pass_number):
            flags.setdefault(case.case_id, set()).update(case.flags)
    return [replace(c, unseen=True, flags=tuple(sorted({*c.flags, *flags.get(c.case_id, ())}))) for c in cases]


def _save(path: Path, content: dict) -> None:
    """Writes a file in one step, so an interruption cannot leave half of one."""
    partial = path.with_suffix(".partial")
    with partial.open("w", encoding="utf-8", newline="\n") as file:
        json.dump(content, file, indent=1)
        file.flush()
        os.fsync(file.fileno())
    partial.rename(path)  # Fails on Windows if the file exists, so a result can never be replaced.
