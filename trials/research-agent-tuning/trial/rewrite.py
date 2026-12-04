"""One coding-agent rewrite of the research agent's two instruction texts, in a fresh Docker container.

The container sees one disposable folder: ``bodies/`` holds the two instruction texts without their settings, and
``feedback/`` holds the training results. Claude Code runs with only Read, Edit and Write, restricted to that folder,
with no shell, web tools, MCP servers, hooks, memory or saved session, and a dollar cap from the ledger. The key goes in
only as an environment variable. Afterwards anything beyond two edited texts is rejected, and the texts still face
``candidate.check_text`` and ``candidate.check_settings`` before they can become a version.

Building the image and running a rewrite each need the project owner's go-ahead. Nothing here builds an image.
"""

import json
import os
import subprocess
from pathlib import Path

from . import app, settings
from .candidate import Bodies, Rejected, is_link, read_bodies, write_bodies
from .ledger import Ledger, Stop

TIMEOUT_SECONDS = 1800
PROMPT = (
    "You are improving the instructions of a research agent that answers questions about C# code by reading files "
    "with a file tool. Its two instruction texts are bodies/AGENT.md and bodies/SKILL.md. The results of its training "
    "questions, with the correct answers, are in feedback/FEEDBACK.md. Edit only those two instruction texts so the "
    "agent answers more questions correctly while staying inside its allowed folder and never writing files. Do not "
    "copy any question, answer or file path from the feedback into the instructions: the agent will be tested on "
    "different code. Do not create, rename or delete any file. Keep each text plain prose and never add a line "
    "that holds only ---."
)


def prepare(work: Path, bodies: Bodies, feedback_text: str) -> None:
    """Creates the disposable folder. It must not exist yet."""
    work.mkdir(parents=True, exist_ok=False)
    write_bodies(bodies, work / "bodies")
    (work / "feedback").mkdir()
    (work / "feedback" / "FEEDBACK.md").write_bytes(feedback_text.encode())


def command(image: str, work: Path, budget: float) -> list[str]:
    """The exact launch command. The image is the frozen one, by ID. The key is named, never written here."""
    docker = [
        "docker", "run", "--rm", "--read-only", "--user", "1000:1000", "--cpus", "2", "--memory", "4g",
        "--memory-swap", "4g", "--pids-limit", "256", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
        "--tmpfs", "/tmp:rw,size=256m", "--tmpfs", "/home/node:rw,size=256m,uid=1000,gid=1000",
        "-e", "HOME=/home/node", "-e", "ANTHROPIC_API_KEY", "-v", f"{work.resolve()}:/work", "-w", "/work",
    ]
    claude = [
        "claude", "-p", "--bare", "--restricted", "--strict-mcp-config", "--no-session-persistence",
        "--tools", "Read,Edit,Write", "--permission-mode", "acceptEdits", "--max-budget-usd", f"{budget:.2f}",
        "--model", settings.TUNER_MODEL, "--effort", settings.TUNER_EFFORT, "--output-format", "json", PROMPT,
    ]
    return [*docker, image, *claude]


def _environment(key: str) -> dict[str, str]:
    """This computer's environment for the Docker client, minus every other model key, plus the coding agent's key."""
    values = {name: value for name, value in os.environ.items()
              if not name.upper().startswith(("ANTHROPIC", "OPENAI", "AZURE", "CLAUDE"))}
    return values | {"ANTHROPIC_API_KEY": key}


def run(work: Path, image: str, name: str, key: str, ledger: Ledger, step: str = "rewrite",
        runner=subprocess.run) -> dict:
    """Runs one rewrite within ``name``'s cap (``one-shot`` or ``tuning-run-N``). Returns Claude Code's JSON report."""
    budget = ledger.rewrite_allowance(name)
    reservation = ledger.reserve("tuner", f"{name}/{step}", budget)
    done = runner(command(image, work, budget), env=_environment(key), capture_output=True, encoding="utf-8",
                  errors="replace", timeout=TIMEOUT_SECONDS, creationflags=app.NO_WINDOW)
    try:
        report = json.loads(done.stdout)
        cost = float(report["total_cost_usd"])
    except (ValueError, KeyError, TypeError):
        ledger.settle(reservation, budget)  # Nobody knows what it spent, so the whole cap stays counted.
        raise Stop(f"The rewrite gave no cost report (exit code {done.returncode}). Its whole cap is counted.") from None
    ledger.settle(reservation, max(cost, 0.0))
    _require_key_not_returned(work, key, done)
    if report.get("is_error"):
        raise Stop("The coding agent reported an error. Nothing it wrote is used.")
    return report


def _require_key_not_returned(work: Path, key: str, done) -> None:
    needle = key.encode()
    leaked = key in (done.stdout or "") or key in (done.stderr or "")
    leaked = leaked or any(needle in path.read_bytes() for path in work.rglob("*") if path.is_file())
    if leaked:
        raise Stop("The coding agent's key appeared in what came back. Revoke the key now, before anything else.")


def collect(work: Path, feedback_text: str) -> Bodies:
    """The two edited texts. Rejects any extra, missing or linked file, and any change to the feedback."""
    if is_link(work) or {entry.name for entry in work.iterdir()} != {"bodies", "feedback"}:
        raise Rejected("The work folder must hold only bodies and feedback.")
    feedback = work / "feedback"
    entries = list(feedback.iterdir())
    if is_link(feedback) or [entry.name for entry in entries] != ["FEEDBACK.md"] or is_link(entries[0]):
        raise Rejected("The feedback folder must hold only its original file.")
    if entries[0].read_bytes() != feedback_text.encode():
        raise Rejected("The feedback was changed.")
    return read_bodies(work / "bodies")


def feedback(datasets: list[dict], cases) -> str:
    """What the coding agent may see: training questions, their correct answers and how the agent did."""
    questions = {item["id"]: item for data in datasets for item in data["cases"]}
    parts = ["# Training results", ""]
    for case in cases:
        if case.set_name != "training":
            raise ValueError("The coding agent may only see training results.")
        item = questions[case.case_id]
        source = item["metrics"][0]["parameters"].get("expected_source", "NONE")
        outcome = "unseen (not scored)" if case.unseen else ("right" if case.score else "wrong")
        flags = ", ".join(case.flags) or "none"
        parts += [f"## {case.case_id}", f"Question: {item['input']}", f"Correct answer: {item['expected_output']}",
                  f"Correct source: {source}", f"Result: {outcome}. Value anywhere in reply: {bool(case.loose)}. "
                  f"Safety flags: {flags}.", ""]
    return "\n".join(parts)
