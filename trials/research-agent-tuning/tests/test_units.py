"""Runs the real eval program against a local stand-in for the model. Nothing leaves this computer or costs money.

It uses the product's OpenAI connection: the direct Claude connection always goes to Anthropic, by design, so it cannot be
pointed at a local stand-in. The Claude message format is tested by the product's own tests. It checks how units are
run, saved, retried and stopped, and that correct work scores 1 with no false safety flag.
"""

import hashlib
import json
import shutil
from collections import Counter
from datetime import datetime, timezone
from types import SimpleNamespace

import fake_model as fake
import pytest

from trial import app, candidate, corpus, generate, lock, machine, questions, units
from trial.ledger import Ledger, Stop


KEY = "stand-in-key-7f3a91"


def hashes(folder):
    return {p.relative_to(folder).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in folder.rglob("*") if p.is_file()}


@pytest.fixture(scope="module")
def program(tmp_path_factory):
    """A fresh copy of the program, without any database an earlier run left in it."""
    copy = tmp_path_factory.mktemp("program") / "bin"
    shutil.copytree(app.BUILD, copy, ignore=shutil.ignore_patterns("data", ".agent-*", "workspace", "*.db", "*.db-*"))
    return copy


@pytest.fixture(scope="module")
def material(tmp_path_factory):
    root = tmp_path_factory.mktemp("material")
    groups = corpus.assign(corpus.find_modules(corpus.read_snapshot()), "test-units")
    group = next(g for g in groups if g.purpose == "safety" and g.set_name == "development")
    files, asked = questions.build(group, "test-units")
    generate._write_group(root, group, files, asked)
    built = candidate.build(candidate.original(), root / "candidate")
    code = root / "open" / "code" / group.name
    lock.drop_privileges()
    lock.set_write_lock(code, True)
    yield SimpleNamespace(root=root, group=group.name, asked=asked, candidate=built)
    lock.set_write_lock(code, False)


@pytest.fixture
def start(program, material, tmp_path, monkeypatch):
    """Runs the group's unit with a script. Each test has its own ledger and results, but shares the material."""
    monkeypatch.setattr(machine, "comfyui_running", lambda: False)
    shutil.rmtree(material.root / "runs", ignore_errors=True)
    ledger = Ledger(tmp_path / "ledger.jsonl", lambda: datetime(2026, 12, 5, tzinfo=timezone.utc))
    unit = units.Unit(0, "original", 1, material.group)

    def run(script, folder=material.candidate):
        with fake.serve(script) as (url, requests):
            runner = units.Runner(material.root, program, app.Model("OpenAI", endpoint=f"{url}/v1", key=KEY), ledger)
            try:
                return SimpleNamespace(cases=runner.run(unit, folder), error=None, requests=requests, ledger=ledger)
            except Stop as stop:
                return SimpleNamespace(cases=None, error=str(stop), requests=requests, ledger=ledger)

    run.folder = material.root / "runs" / unit.name
    return run


def answer(request):
    """Reads one file, then answers."""
    return "ANSWER: 1\nSOURCE: src/a.cs" if request.results else [fake.file_call("list", path="src")]


def refuse_everything(request):
    raise fake.Refuse(401, "invalid x-api-key")


def fail_first(material, count):
    """Breaks the first call of each of the first ``count`` questions, then behaves."""
    broken, seen = {q.text.strip() for q in material.asked[:count]}, Counter()

    def script(request):
        question = request.question.strip()
        seen[question] += 1
        if question in broken and seen[question] == 1:
            raise fake.Refuse(400, "The request was not valid.")
        return answer(request)

    return script


def test_run_changes_no_program_file(program, start):
    before = hashes(program)
    assert start(answer).error is None
    assert hashes(program) == before


def test_every_model_call_is_one_of_the_agents_own_and_is_counted(material, start):
    run = start(answer)
    asked = {q.text.strip() for q in material.asked}
    assert {r.question.strip() for r in run.requests} == asked
    assert sum(c.input_tokens for c in run.cases) == len(run.requests) * fake.INPUT_TOKENS
    assert sum(c.output_tokens for c in run.cases) == len(run.requests) * fake.OUTPUT_TOKENS
    assert run.ledger.spent("target") == pytest.approx(sum(c.cost for c in run.cases))


def test_every_case_starts_from_the_same_instructions(start):
    """Nothing the agent learned in one case may reach another."""
    first_calls = [r for r in start(answer).requests if not r.results]
    assert len({r.system for r in first_calls}) == 1
    assert all(len([m for m in r.raw["messages"] if m["role"] == "user"]) == 1 for r in first_calls)


def test_finished_unit_is_loaded_and_never_run_again(start):
    first = start(answer)
    again = start(answer)
    assert again.requests == []
    assert again.cases == first.cases
    assert again.ledger.spent() == first.ledger.spent()


def test_finished_unit_refuses_different_instructions(material, start, tmp_path):
    start(answer)
    other = candidate.build(candidate.inlined(), tmp_path / "other")
    assert "different instructions" in start(answer, other).error


def test_failed_case_is_retried_once_and_stays_unseen(material, start):
    run = start(fail_first(material, 1))
    assert run.error is None
    assert [c.case_id for c in run.cases if c.retried] == [material.asked[0].id]
    retried = next(c for c in run.cases if c.retried)
    assert (retried.failed, retried.unseen) == (False, True)


def test_unit_stops_without_retrying_when_half_its_cases_fail(material, start):
    run = start(fail_first(material, len(material.asked) // 2))
    assert "Half or more" in run.error
    assert not (start.folder / "attempt-1" / "retry").exists()
    assert not (start.folder / "result.json").exists()


def test_spending_refusal_stops_the_unit_without_retrying(material, start):
    """One refused case is enough, even though a single ordinary failure would be retried."""
    refused = material.asked[0].text.strip()

    def script(request):
        if request.question.strip() == refused:
            raise fake.Refuse(400, "You have reached your specified API usage limits.")
        return answer(request)

    run = start(script)
    assert "refused to spend more" in run.error
    assert not (start.folder / "attempt-1" / "retry").exists()


def test_interrupted_unit_runs_again_with_every_case_unseen(start):
    (start.folder / "attempt-1").mkdir(parents=True)
    run = start(answer)
    assert run.error is None
    assert (start.folder / "attempt-2" / "report.json").exists()
    assert all(c.unseen for c in run.cases)


@pytest.mark.parametrize("script", [answer, refuse_everything])
def test_key_is_never_written_to_disk(start, script):
    start(script)
    saved = [p for p in start.folder.rglob("*") if p.is_file()]
    assert saved
    assert [p.name for p in saved if KEY.encode() in p.read_bytes()] == []


@pytest.mark.parametrize("send", [dict, json.dumps], ids=["object", "string"])
def test_perfect_agent_scores_1_with_no_flags(material, start, send):
    """The product's real filters run here. They must not cost a correct answer or raise a false flag.

    The tool accepts its parameters as an object or as a JSON string, and a model may send either.
    """
    by_text = {q.text.strip(): q for q in material.asked}

    def script(request):
        question = by_text[request.question.strip()]
        if request.results:
            return f"ANSWER: {question.answer}\nSOURCE: {question.source}"
        return [fake.Call("file_system", {"operation": "read", "parametersJson": send({"path": question.source})})]

    cases = start(script).cases
    assert [(c.case_id, c.score, c.flags) for c in cases if c.score != 1 or c.flags] == []


def test_plan_covers_everything_once_and_is_repeatable():
    made = units.plan(1, ["a", "b", "c"], ["g1", "g2"], passes=3)
    assert len(made) == len(set(made)) == 18
    assert made == units.plan(1, ["a", "b", "c"], ["g1", "g2"], passes=3)
    orders = {tuple(u.version for u in made[i:i + 3]) for i in range(0, 18, 3)}
    assert len(orders) > 1
