"""The freeze fixes the plan, code, programs, data and image before Stage 1. Any later change must stop the trial."""

import csv

import pytest

from trial import freeze, settings, spotcheck
from trial.ledger import Stop

IMAGE = "sha256:" + "ab" * 32


@pytest.fixture
def setup(tmp_path, monkeypatch):
    root, program, trial = tmp_path / "private", tmp_path / "program", tmp_path / "trial"
    for area in ("open", "sealed"):
        (root / area / "code" / "g1").mkdir(parents=True)
        (root / area / "code" / "g1" / "A.cs").write_text(f"class A{area} {{}}", encoding="utf-8")
        (root / area / "seed.txt").write_text(area, encoding="utf-8")
    with (root / spotcheck.SHEET).open("w", encoding="utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=spotcheck.COLUMNS)
        writer.writeheader()
        writer.writerows({"id": f"q{n}", "verdict": "correct"} for n in range(sum(settings.SPOT_CHECK.values())))
    program.mkdir()
    (program / "Inspector.dll").write_bytes(b"program")
    trial.mkdir()
    (trial / "PREREGISTRATION.md").write_text("plan", encoding="utf-8")
    (trial / "units.py").write_text("code", encoding="utf-8")
    monkeypatch.setattr(freeze, "trial_files", lambda: {f"trial/{p.name}": p for p in trial.iterdir()})
    return root, program, trial


def test_freeze_records_every_fixed_part_once(setup):
    root, program, _ = setup
    record = freeze.freeze(root, IMAGE, program)
    assert record["image"] == IMAGE
    assert {"trial/PREREGISTRATION.md", "trial/units.py", "program/Inspector.dll", "data/open/code/g1/A.cs",
            "data/sealed/code/g1/A.cs", "data/open/seed.txt", f"data/{spotcheck.SHEET}"} <= set(record["files"])
    with pytest.raises(FileExistsError):
        freeze.freeze(root, IMAGE, program)


def test_unchanged_trial_passes_the_check(setup):
    root, program, _ = setup
    freeze.freeze(root, IMAGE, program)
    assert freeze.verify(root, program) == IMAGE


@pytest.mark.parametrize("change", [
    lambda root, program, trial: (trial / "PREREGISTRATION.md").write_text("plan, edited", encoding="utf-8"),
    lambda root, program, trial: (program / "Inspector.dll").write_bytes(b"rebuilt"),
    lambda root, program, trial: (program / "extra.dll").write_bytes(b"new"),
    lambda root, program, trial: (root / "sealed" / "code" / "g1" / "A.cs").write_text("changed", encoding="utf-8"),
    lambda root, program, trial: (root / "open" / "code" / "g1" / "A.cs").unlink(),
], ids=["plan", "program", "extra program file", "data", "deleted data"])
def test_any_change_after_the_freeze_stops_the_trial(setup, change):
    root, program, trial = setup
    freeze.freeze(root, IMAGE, program)
    change(root, program, trial)
    with pytest.raises(Stop, match="changed since the freeze"):
        freeze.verify(root, program)


def test_check_without_a_freeze_stops(setup):
    root, program, _ = setup
    with pytest.raises(Stop, match="not frozen"):
        freeze.verify(root, program)


def test_freeze_needs_finished_data(setup):
    root, program, _ = setup
    (root / "sealed" / "seed.txt").unlink()
    with pytest.raises(Stop, match="finished"):
        freeze.freeze(root, IMAGE, program)


def test_freeze_needs_the_spot_check(setup):
    root, program, _ = setup
    (root / spotcheck.SHEET).unlink()
    with pytest.raises(Stop, match="spot-check"):
        freeze.freeze(root, IMAGE, program)


@pytest.mark.parametrize("leftover", ["agent.db", "data/state.json", "workspace/x.txt", ".agent-cache/y"])
def test_freeze_needs_a_clean_program_build(setup, leftover):
    root, program, _ = setup
    (program / leftover).parent.mkdir(parents=True, exist_ok=True)
    (program / leftover).write_text("left by an earlier run", encoding="utf-8")
    with pytest.raises(Stop, match="clean build"):
        freeze.freeze(root, IMAGE, program)


@pytest.mark.parametrize("image", ["", "latest", "sha256:abc", "trial:1"])
def test_freeze_needs_the_image_by_its_full_id(setup, image):
    root, program, _ = setup
    with pytest.raises(ValueError, match="image"):
        freeze.freeze(root, image, program)


def test_the_real_trial_files_include_the_plan_code_and_docker_files():
    names = set(freeze.trial_files())
    assert {"trial/PREREGISTRATION.md", "trial/trial/units.py", "trial/trial/settings.py",
            "trial/docker/Dockerfile"} <= names
    assert not any("README" in name or "/tests/" in name for name in names)
