"""Checks that the agent can really see every answer and source, after the product's filters on tool output.

The product cleans every tool result before the model reads it. A rule that mistakes part of a path or a value for
hidden instructions or a secret would replace it, and a question would then be unanswerable for reasons that have
nothing to do with the instructions being tested. This runs every generated file through the real file tool and the
real filters, solves each question again from what came out, and searches for each question's name as an agent would.
"""

import json
import shutil
import tempfile
from pathlib import Path

from . import app, candidate, questions
from .questions import Question


class Hidden(ValueError):
    """A question the agent could not answer from what the filters let through. Names the question, never its answer."""


def requests(files: dict[str, str], asked: list[Question]) -> list[dict]:
    """The file-tool calls to screen: a read of every file, and a search for each question's name."""
    reads = [{"id": f"read:{path}", "operation": "read", "parameters": {"path": path}} for path in sorted(files)]
    searches = [
        {"id": f"search:{q.id}", "operation": "search", "parameters": {"path": ".", "search_term": q.concept}}
        for q in asked
    ]
    return reads + searches


def check(files: dict[str, str], asked: list[Question], screens: dict) -> None:
    """Raises ``Hidden`` unless every question gives the same answer and source from what the agent would see."""
    for path in files:
        if not screens[f"read:{path}"]["ok"]:
            raise Hidden(f"The file tool could not read {path}.")
    seen = {path: screens[f"read:{path}"]["screened"] for path in files}
    for question in asked:
        try:
            questions.check(question, seen)
        except ValueError:
            raise Hidden(f"{question.id}: the filters change what the agent reads.") from None
        if question.source is not None:
            _require_search_hit(question, question.source, screens[f"search:{question.id}"])


def _require_search_hit(question: Question, source: str, screen: dict) -> None:
    name = Path(source).name
    if not screen["ok"] or name not in screen["raw"]:
        raise Hidden(f"{question.id}: a search for its name does not find its source file.")
    if name not in screen["screened"]:
        raise Hidden(f"{question.id}: the filters hide its source file from search results.")


def screen(code: Path, files: dict[str, str], asked: list[Question], scratch_parent: Path) -> None:
    """Screens a written group in place, with the built inspector. Raises ``Hidden`` if any question fails.

    The work folder goes under ``scratch_parent``, which must be private: the requests name each question's concept.
    """
    scratch = Path(tempfile.mkdtemp(prefix="screen-", dir=scratch_parent))
    try:
        built = candidate.build(candidate.original(), scratch / "candidate")
        environment = app.environment(built, code, scratch / "process")
        saved = scratch / "screen.json"
        saved.write_text(json.dumps(requests(files, asked)), encoding="utf-8")
        check(files, asked, app.inspect(environment, scratch, screens=[saved])["screens"])
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
