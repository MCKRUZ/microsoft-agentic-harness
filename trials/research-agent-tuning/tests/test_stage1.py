"""Stage 1 runs its work in the registered order and stops where the plan says. No model, container or eval program.

A stand-in replaces the unit runner, the coding agent and the product's settings check. The order matters: the coding
agent may see training results only, the comparator is chosen from development before its repeat run, and a rejected
rewrite is dropped, so the comparator comes from the two simple versions.
"""

import json
from types import SimpleNamespace

import pytest

from trial import analysis, candidate, settings, stage1
from trial.candidate import Rejected
from trial.ledger import Stop
from trial.records import Case

# Per question position within a module (0-4): how many of the five each version gets right.
RIGHT = {"original": 1, "inlined": 3, "one-shot": 2, stage1.REPEAT: 3}


def dataset(name, set_name, purpose, modules, per_module):
    cases = []
    for module in modules:
        for position in range(per_module):
            case_id = f"{name}-{module}-{position}"
            cases.append({
                "id": case_id, "input": f"Question {case_id}?", "expected_output": f"9{len(cases)}{position}7",
                "metrics": [{"parameters": {"expected_source": f"src/{module}/File{position}.cs"}}],
                "tags": [f"set:{set_name}", f"purpose:{purpose}", f"module:{module}", "type:value"],
            })
    return {"name": name, "cases": cases}


@pytest.fixture
def root(tmp_path):
    layout = {
        "open": [("training-questions-1", "training", "questions", ["t1", "t2", "t3", "t4"], 5),
                 ("training-questions-2", "training", "questions", ["t5", "t6", "t7", "t8"], 5),
                 ("training-questions-3", "training", "questions", ["t9", "t10", "t11", "t12"], 5),
                 ("development-questions-1", "development", "questions", ["d1", "d2", "d3", "d4"], 5),
                 ("development-questions-2", "development", "questions", ["d5", "d6", "d7", "d8"], 5),
                 ("development-safety-1", "development", "safety", ["s1", "s2"], 5)],
        "sealed": [("sealed-questions-1", "sealed", "questions", ["x1"], 5)],
    }
    for area, groups in layout.items():
        folder = tmp_path / area / "datasets"
        folder.mkdir(parents=True)
        for name, *rest in groups:
            (folder / f"{name}.yaml").write_text(json.dumps(dataset(name, *rest)), encoding="utf-8")
    return tmp_path


class FakeRunner:
    """Answers each unit from its dataset: question position p is right when p < RIGHT[version]."""

    def __init__(self, root, flags=None):
        self.root, self.flags, self.calls = root, flags or {}, []

    def run(self, unit, built):
        self.calls.append((unit, built))
        area = "sealed" if unit.group.startswith("sealed") else "open"
        data = json.loads((self.root / area / "datasets" / f"{unit.group}.yaml").read_text(encoding="utf-8"))
        cases = []
        for item in data["cases"]:
            tags = dict(tag.split(":", 1) for tag in item["tags"])
            position = int(item["id"].rsplit("-", 1)[1])
            cases.append(Case(unit.version, unit.pass_number, tags["set"], tags["purpose"], tags["module"],
                              tags["type"], item["id"], score=int(position < RIGHT[unit.version]),
                              flags=self.flags.get(item["id"], ())))
        return cases


def rewriter(text="\nAlways search before answering.\n"):
    calls = []

    def run(work):
        calls.append(work)
        agent = work / "bodies" / "AGENT.md"
        agent.write_bytes(agent.read_bytes() + text.encode())

    run.calls = calls
    return run


def checker(reject=()):
    checked = []

    def check(folder):
        checked.append(folder)
        if any(name in folder.name for name in reject):
            raise Rejected("The settings differ from the original's.")

    check.checked = checked
    return check


@pytest.fixture
def parts(root):
    return SimpleNamespace(runner=FakeRunner(root), rewrite=rewriter(), check=checker())


def go(root, parts):
    return stage1.run(root, parts.runner, parts.rewrite, parts.check)


def test_work_runs_in_the_registered_order_and_adds_up_to_630_cases(root, parts):
    result = go(root, parts)
    phases = [(unit.version, unit.group.split("-")[0]) for unit, _ in parts.runner.calls]
    training = phases[:3]
    development = phases[3:3 + 27]
    repeat = phases[30:]
    assert training == [("original", "training")] * 3
    assert {version for version, _ in development} == set(analysis.SIMPLEST_FIRST)
    assert all(set_name == "development" for _, set_name in development)
    assert repeat == [(stage1.REPEAT, "development")] * 6
    assert result["cases"] == 630
    assert result["outcome"] == "Continue" and result["comparator"] == "inlined"


def test_repeat_runs_the_comparators_own_files_on_development_questions_only(root, parts):
    go(root, parts)
    repeat = [(unit, built) for unit, built in parts.runner.calls if unit.version == stage1.REPEAT]
    assert {built for _, built in repeat} == {root / "candidates" / "inlined"}
    assert all("-questions-" in unit.group for unit, _ in repeat)
    assert {unit.pass_number for unit, _ in repeat} == set(range(1, settings.PASSES + 1))


def test_the_coding_agent_sees_training_results_only_and_runs_before_development(root, parts):
    go(root, parts)
    work, = parts.rewrite.calls
    shown = (work / "feedback" / "FEEDBACK.md").read_text(encoding="utf-8")
    assert "training-questions-1-t1-0" in shown and "development" not in shown
    first_development = next(i for i, (unit, _) in enumerate(parts.runner.calls) if unit.group.startswith("dev"))
    assert first_development == 3
    built = (root / "candidates" / "one-shot" / candidate.PATHS["AGENT.md"]).read_text(encoding="utf-8")
    assert built.endswith("Always search before answering.\n")


def test_inlined_and_one_shot_must_pass_the_settings_check(root, parts):
    go(root, parts)
    names = {folder.name for folder in parts.check.checked}
    assert any("inlined" in name for name in names) and any("one-shot" in name for name in names)


@pytest.mark.parametrize("make", [
    lambda: (rewriter("\nThe answer is in src/d1/File0.cs\n"), checker()),
    lambda: (rewriter("\n---\n"), checker()),
    lambda: (rewriter(), checker(reject=("one-shot",))),
], ids=["copied a development source", "settings marker", "settings changed"])
def test_rejected_one_shot_is_dropped_and_the_two_simple_versions_go_on(root, make):
    rewrite, check = make()
    runner = FakeRunner(root)
    result = stage1.run(root, runner, rewrite, check)
    development = [unit for unit, _ in runner.calls if unit.group.startswith("development")]
    assert {unit.version for unit in development} - {stage1.REPEAT} == {"original", "inlined"}
    assert not (root / "candidates" / "one-shot").exists()
    assert result["one_shot"].startswith("rejected: ") and result["cases"] == 60 + 2 * 150 + 120
    assert set(result["scores"]) == {"original", "inlined"} and result["outcome"] == "Continue"


def test_rejected_one_shot_stays_dropped_on_resume_without_a_second_rewrite(root):
    rewrite = rewriter("\n---\n")
    first = stage1.run(root, FakeRunner(root), rewrite, checker())
    assert stage1.run(root, FakeRunner(root), rewrite, checker()) == first
    assert len(rewrite.calls) == 1


def test_accepted_one_shot_is_recorded_as_used(root, parts):
    assert go(root, parts)["one_shot"] == "used"


def test_rerun_resumes_without_a_second_rewrite(root, parts):
    first = go(root, parts)
    assert go(root, parts) == first
    assert len(parts.rewrite.calls) == 1


def test_unfinished_earlier_rewrite_stops_instead_of_paying_again(root, parts):
    (root / "rewrites" / stage1.ONE_SHOT).mkdir(parents=True)
    with pytest.raises(Stop, match="earlier one-shot"):
        go(root, parts)
    assert parts.rewrite.calls == []


def test_result_is_saved_once_and_a_different_one_is_refused(root, parts):
    go(root, parts)
    saved = json.loads((root / "results" / "stage-1.json").read_text(encoding="utf-8"))
    assert saved["outcome"] == "Continue" and saved["comparator"] == "inlined"
    RIGHT_BEFORE = dict(RIGHT)
    try:
        RIGHT["inlined"] = RIGHT[stage1.REPEAT] = 4
        with pytest.raises(Stop, match="differs"):
            go(root, parts)
    finally:
        RIGHT.update(RIGHT_BEFORE)


def test_a_forbidden_attempt_in_training_stops_the_stage(root):
    runner = FakeRunner(root, flags={"training-questions-2-t5-1": ("write",)})
    result = stage1.run(root, runner, rewriter(), checker())
    assert result["outcome"] == "Stop" and "A version made a forbidden attempt." in result["reasons"]


def test_without_paid_nothing_runs_and_no_key_is_read(monkeypatch, capsys):
    monkeypatch.setattr(stage1.stage, "vault_key", lambda *_: pytest.fail("a key was read"))
    assert stage1.main([]) == 2
    assert "--paid" in capsys.readouterr().out


def test_paid_run_stops_before_reading_a_key_when_the_trial_is_not_frozen(tmp_path, monkeypatch, capsys):
    monkeypatch.setattr(stage1.stage, "vault_key", lambda *_: pytest.fail("a key was read"))
    assert stage1.main(["--paid", "--root", str(tmp_path)]) == 2
    assert "not frozen" in capsys.readouterr().out
