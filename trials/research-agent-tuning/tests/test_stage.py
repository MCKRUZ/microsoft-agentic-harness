"""Stage 0 must prove its setup before any case runs, and must rehearse for free on the product's Echo stand-in model.

The rehearsal runs the real eval program on one generated training group in a temporary folder. Echo sends nothing
anywhere and costs nothing, so it checks the plumbing only: Echo cannot answer, so every case scores 0.
"""

import json
import shutil
from types import SimpleNamespace

import pytest

from trial import app, candidate, corpus, generate, lock, machine, questions, settings, stage
from trial.ledger import Stop


def good_report(built, code, model):
    return {
        "config": {
            "allowed_base_paths": [str(code)], "exporters": [], "mcp_servers": [],
            "client_type": model.client, "model": model.name, "has_key": model.key is not None,
            "price": dict(zip(("InputPerMillion", "OutputPerMillion"), settings.PRICES[settings.TARGET_MODEL])),
            "prompt_caching": False, "classification_mode": "Off", "skill_evidence": False,
        },
        "agent": {"FilePath": str(built / "agents" / "research-agent" / "AGENT.md"),
                  "Instructions": candidate.original().agent},
    }


@pytest.fixture
def setup(tmp_path):
    model = app.Model(settings.TARGET_CLIENT, key="stand-in")
    built, code = tmp_path / "candidate", tmp_path / "code"
    return SimpleNamespace(model=model, built=built, code=code, report=good_report(built, code, model))


def test_correct_setup_has_no_problems(setup):
    assert stage.check_setup(setup.report, setup.built, setup.code, setup.model) == []


@pytest.mark.parametrize("change", [
    lambda r, s: r["config"].update(allowed_base_paths=[str(s.code), "C:\\"]),
    lambda r, s: r["config"].update(exporters=["otlp"]),
    lambda r, s: r["config"].update(mcp_servers=["outside"]),
    lambda r, s: r["config"].update(client_type="Anthropic"),
    lambda r, s: r["config"].update(model="claude-opus-5-5"),
    lambda r, s: r["config"].update(has_key=False),
    lambda r, s: r["config"].update(price=None),
    lambda r, s: r["config"].update(price={"InputPerMillion": 0.10, "OutputPerMillion": 0.0}),
    lambda r, s: r["config"].update(prompt_caching=True),
    lambda r, s: r["config"].update(classification_mode="Enforce"),
    lambda r, s: r["config"].update(skill_evidence=True),
    lambda r, s: r["agent"].update(FilePath=str(s.code / "AGENT.md")),
    lambda r, s: r["agent"].update(Instructions="Answer from memory."),
], ids=["extra folder", "telemetry", "outside tools", "client", "model", "key", "no price", "wrong price",
        "caching", "classification", "skill evidence", "agent folder", "instructions"])
def test_each_setup_fault_is_reported(setup, change):
    change(setup.report, setup)
    assert len(stage.check_setup(setup.report, setup.built, setup.code, setup.model)) == 1


def test_stage0_takes_the_first_training_group_only(tmp_path):
    datasets = tmp_path / "open" / "datasets"
    datasets.mkdir(parents=True)
    for name in ("development-01", "training-07", "training-03"):
        (datasets / f"{name}.yaml").write_text("{}", encoding="utf-8")
    assert stage.stage0_unit(tmp_path) == stage.units.Unit(0, "original", 1, "training-03")


def test_stage0_without_data_stops(tmp_path):
    with pytest.raises(Stop):
        stage.stage0_unit(tmp_path)


def test_rehearsal_is_refused_in_the_real_data_folder():
    # A finished unit is never run again, so an Echo run there would stand in for the paid run's results.
    with pytest.raises(Stop, match="rehearsal"):
        stage.run(settings.PRIVATE_ROOT, app.Model())


@pytest.fixture
def rehearsal(tmp_path, monkeypatch):
    """One training group, written and locked as the generator would, plus a fresh copy of the program."""
    monkeypatch.setattr(machine, "comfyui_running", lambda: False)
    root = tmp_path / "private"
    groups = corpus.assign(corpus.find_modules(corpus.read_snapshot()), "test-stage")
    group = next(g for g in groups if g.set_name == "training")
    files, asked = questions.build(group, "test-stage")
    generate._write_group(root, group, files, asked)
    code = root / generate.area(group.set_name) / "code" / group.name
    lock.drop_privileges()
    generate.lock_code(code)
    program = tmp_path / "program"
    shutil.copytree(app.BUILD, program, ignore=shutil.ignore_patterns("data", ".agent-*", "workspace", "*.db", "*.db-*"))
    yield SimpleNamespace(root=root, group=group.name, asked=asked, program=program)
    lock.set_write_lock(code, False)


def test_echo_rehearsal_runs_stage0_end_to_end_for_free(rehearsal):
    result = stage.run(rehearsal.root, app.Model(), program=rehearsal.program)

    assert result["unit"] == stage.units.Unit(0, "original", 1, rehearsal.group).name
    assert result["cases"] == len(rehearsal.asked) == settings.MODULES_PER_GROUP * settings.QUESTIONS_PER_MODULE
    assert (result["correct"], result["failed"], result["long_prompt_possible"]) == (0, 0, 0)
    # Echo spends nothing, but it reports token counts, so the trial prices them as Haiku would. That proves the
    # cost path runs; the figure is on paper only.
    price_in, price_out = settings.PRICES[settings.TARGET_MODEL]
    priced = (result["input_tokens"] * price_in + result["output_tokens"] * price_out) / 1_000_000
    assert result["input_tokens"] > 0 and result["cost_usd"] == pytest.approx(priced, abs=1e-4)
    entries = [json.loads(line) for line in (rehearsal.root / "ledger.jsonl").read_text().splitlines()]
    assert entries and all(entry.get("account", "target") == "target" for entry in entries)
    # Running again loads the finished unit instead of running it a second time.
    assert stage.run(rehearsal.root, app.Model(), program=rehearsal.program) == result
