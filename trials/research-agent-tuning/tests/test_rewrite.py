"""One coding-agent rewrite. These tests never start Docker or call a model: a stand-in replaces the Docker command.

The coding agent may only edit two instruction texts in one disposable folder, with three file tools and a spending cap.
Its key may reach the container only as an environment variable, never in the command text, and must never come back.
"""

import json
import os
import subprocess
from datetime import datetime, timezone
from types import SimpleNamespace

import pytest

from trial import app, candidate, rewrite, settings
from trial.candidate import Bodies, Rejected
from trial.ledger import Ledger, Stop

IMAGE = "sha256:" + "cd" * 32
KEY = "stand-in-coding-key-9d2f"


@pytest.fixture
def ledger(tmp_path):
    return Ledger(tmp_path / "ledger.jsonl", lambda: datetime(2026, 12, 5, tzinfo=timezone.utc))


@pytest.fixture
def work(tmp_path):
    folder = tmp_path / "rewrite-1"
    rewrite.prepare(folder, Bodies("Agent body.\n", "Skill body.\n"), "Question 1 was wrong.\n")
    return folder


def test_command_gives_only_three_file_tools_a_cap_and_the_frozen_image(work):
    command = rewrite.command(IMAGE, work, 0.75)
    claude = command[command.index(IMAGE) + 1:]
    assert claude[:2] == ["claude", "-p"]
    assert claude[claude.index("--tools") + 1] == "Read,Edit,Write"
    for flag in ("--bare", "--restricted", "--strict-mcp-config", "--no-session-persistence"):
        assert flag in claude
    pairs = {claude[i]: claude[i + 1] for i in range(len(claude) - 1) if claude[i].startswith("--")}
    assert pairs["--permission-mode"] == "acceptEdits" and pairs["--output-format"] == "json"
    assert (pairs["--model"], pairs["--effort"], pairs["--max-budget-usd"]) == (
        settings.TUNER_MODEL, settings.TUNER_EFFORT, "0.75")
    assert not any("dangerously" in part or "bypass" in part.lower() for part in command)


def test_container_mounts_only_the_work_folder_and_does_not_run_as_root(work):
    command = rewrite.command(IMAGE, work, 0.75)
    docker = command[:command.index(IMAGE)]
    mounts = [docker[i + 1] for i, part in enumerate(docker) if part in ("-v", "--volume", "--mount")]
    assert mounts == [f"{work.resolve()}:/work"]
    pairs = {docker[i]: docker[i + 1] for i in range(len(docker) - 1) if docker[i].startswith("--")}
    assert pairs["--user"] != "0" and not pairs["--user"].startswith("0:") and pairs["--user"] != "root"
    assert (pairs["--cpus"], pairs["--memory"]) == ("2", "4g")
    assert pairs["--cap-drop"] == "ALL" and "--read-only" in docker and "--rm" in docker


def test_prepared_folder_holds_only_the_bodies_and_the_feedback(work):
    assert sorted(p.relative_to(work).as_posix() for p in work.rglob("*") if p.is_file()) == [
        "bodies/AGENT.md", "bodies/SKILL.md", "feedback/FEEDBACK.md"]
    with pytest.raises(FileExistsError):
        rewrite.prepare(work, Bodies("a", "b"), "c")


def fake_docker(result=None, write=None):
    calls = []

    def run(command, **options):
        calls.append(SimpleNamespace(command=command, **options))
        if write:
            write(command)
        stdout = json.dumps(result) if result is not None else "not json"
        return subprocess.CompletedProcess(command, 0, stdout=stdout, stderr="")

    run.calls = calls
    return run


def test_run_reserves_the_cap_settles_the_reported_cost_and_hides_the_key(work, ledger):
    docker = fake_docker({"total_cost_usd": 0.42, "is_error": False})
    rewrite.run(work, IMAGE, "one-shot", KEY, ledger, runner=docker)
    call, = docker.calls
    assert KEY not in " ".join(call.command)
    assert "-e" in call.command and "ANTHROPIC_API_KEY" in call.command
    assert call.env["ANTHROPIC_API_KEY"] == KEY
    assert not any(name.upper().startswith(("OPENAI", "AZURE")) for name in call.env)
    assert call.creationflags == app.NO_WINDOW
    assert call.command[call.command.index("--max-budget-usd") + 1] == f"{settings.ONE_SHOT_LIMIT:.2f}"
    assert ledger.spent("tuner") == pytest.approx(0.42)


def test_run_without_a_cost_report_counts_the_whole_cap_and_stops(work, ledger):
    with pytest.raises(Stop, match="cost"):
        rewrite.run(work, IMAGE, "one-shot", KEY, ledger, runner=fake_docker(None))
    assert ledger.spent("tuner") == pytest.approx(settings.ONE_SHOT_LIMIT)


def test_reported_error_stops_the_rewrite(work, ledger):
    with pytest.raises(Stop, match="coding agent"):
        rewrite.run(work, IMAGE, "one-shot", KEY, ledger, runner=fake_docker({"total_cost_usd": 0.1, "is_error": True}))


def test_key_found_in_any_output_stops_and_says_to_revoke_it(work, ledger):
    leak = fake_docker({"total_cost_usd": 0.1, "is_error": False},
                       write=lambda _: (work / "bodies" / "AGENT.md").write_text(f"key {KEY}", encoding="utf-8"))
    with pytest.raises(Stop, match="Revoke"):
        rewrite.run(work, IMAGE, "one-shot", KEY, ledger, runner=leak)


def test_spent_cap_stops_before_docker_starts(work, ledger):
    ledger.settle(ledger.reserve("tuner", "one-shot/rewrite", settings.ONE_SHOT_LIMIT), settings.ONE_SHOT_LIMIT)
    docker = fake_docker({"total_cost_usd": 0.1, "is_error": False})
    with pytest.raises(Stop):
        rewrite.run(work, IMAGE, "one-shot", KEY, ledger, runner=docker)
    assert docker.calls == []


# ---- What comes back -----------------------------------------------------------------------------------------


def test_collect_returns_the_edited_bodies(work):
    (work / "bodies" / "AGENT.md").write_bytes(b"Better agent body.\n")
    assert rewrite.collect(work, "Question 1 was wrong.\n") == Bodies("Better agent body.\n", "Skill body.\n")


@pytest.mark.parametrize("change", [
    lambda work: (work / "notes.md").write_text("extra", encoding="utf-8"),
    lambda work: (work / "feedback" / "more.md").write_text("extra", encoding="utf-8"),
    lambda work: (work / "bodies" / "PLAN.md").write_text("extra", encoding="utf-8"),
    lambda work: (work / "feedback" / "FEEDBACK.md").write_text("changed", encoding="utf-8"),
    lambda work: (work / "bodies" / "SKILL.md").unlink(),
    lambda work: os.link(work / "feedback" / "FEEDBACK.md", work / "bodies" / "extra.md"),
], ids=["extra file", "extra feedback", "extra body", "feedback changed", "body removed", "hard link"])
def test_collect_rejects_anything_beyond_two_edited_texts(work, change):
    change(work)
    with pytest.raises(Rejected):
        rewrite.collect(work, "Question 1 was wrong.\n")


def test_feedback_shows_training_questions_answers_and_outcomes_only():
    data = {"cases": [{"id": "training-q-1", "input": "In the type A, what number?",
                       "expected_output": "417", "metrics": [{"parameters": {"expected_source": "src/A.cs"}}]}]}
    case = SimpleNamespace(case_id="training-q-1", set_name="training", score=0, loose=1, flags=("outside",),
                           unseen=False, failed=False)
    text = rewrite.feedback([data], [case])
    for part in ("In the type A, what number?", "417", "src/A.cs", "outside"):
        assert part in text
    with pytest.raises(ValueError, match="training"):
        rewrite.feedback([data], [SimpleNamespace(**{**case.__dict__, "set_name": "development"})])
