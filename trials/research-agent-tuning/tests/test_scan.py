"""The scan must find private data anywhere Git could commit it, and must never pass by having nothing to look for."""

import json
import subprocess

import pytest

from trial import app, scan

SEED = "0f3a9c1d2b4e5f60718293a4b5c6d7e8"
QUESTION = "In the type Limits, what number sets the most orders allowed? Reply with ANSWER: and SOURCE: lines."
ADDED = "MaxOrderBacklog = 482913;"


@pytest.fixture
def private(tmp_path, monkeypatch):
    monkeypatch.setattr(scan, "_public_settings", set)
    root = tmp_path / "private"
    for area in ("open", "sealed"):
        (root / area / "datasets").mkdir(parents=True)
        (root / area / "code" / "g1").mkdir(parents=True)
        (root / area / "seed.txt").write_text(SEED + area + "\n", encoding="utf-8")
    (root / "open" / "datasets" / "g1.yaml").write_text(json.dumps({"cases": [{"input": QUESTION}]}), encoding="utf-8")
    (root / "open" / "code" / "g1" / "Limits.cs").write_text(f"class Limits {{ const int {ADDED} }}", encoding="utf-8")
    return root


@pytest.fixture
def repo(tmp_path):
    folder = tmp_path / "repo"
    folder.mkdir()
    subprocess.run(["git", "init", "-q"], cwd=folder, check=True, creationflags=app.NO_WINDOW)
    (folder / ".gitignore").write_text("ignored/\n", encoding="utf-8")
    (folder / "README.md").write_text("Nothing private here.\n", encoding="utf-8")
    return folder


def test_markers_include_both_seeds_every_question_and_every_added_setting(private):
    found = scan.markers(private)
    assert {SEED + "open", SEED + "sealed", QUESTION, ADDED} <= found


def test_missing_seed_refuses_to_scan(private):
    (private / "sealed" / "seed.txt").unlink()
    with pytest.raises(FileNotFoundError):
        scan.markers(private)


def test_clean_repository_passes(private, repo):
    assert scan.scan(repo, scan.markers(private)) == []


@pytest.mark.parametrize("leak", [SEED + "sealed", QUESTION, ADDED])
def test_leak_in_an_untracked_file_is_found(private, repo, leak):
    (repo / "notes.txt").write_text(f"copied: {leak}\n", encoding="utf-8")
    assert scan.scan(repo, scan.markers(private)) == [repo / "notes.txt"]


def test_leak_in_a_tracked_file_is_found(private, repo):
    (repo / "data.json").write_text(json.dumps({"q": QUESTION}), encoding="utf-8")
    subprocess.run(["git", "add", "data.json"], cwd=repo, check=True, creationflags=app.NO_WINDOW)
    assert scan.scan(repo, scan.markers(private)) == [repo / "data.json"]


def test_ignored_file_is_not_reported_because_git_would_never_add_it(private, repo):
    (repo / "ignored").mkdir()
    (repo / "ignored" / "copy.txt").write_text(SEED + "open", encoding="utf-8")
    assert scan.scan(repo, scan.markers(private)) == []


def test_setting_the_real_code_already_has_is_not_a_marker(private, monkeypatch):
    monkeypatch.setattr(scan, "_public_settings", lambda: {ADDED})
    assert ADDED not in scan.markers(private)
