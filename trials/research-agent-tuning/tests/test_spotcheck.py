"""The spot-check sheet is the human sample checked before the freeze. The freeze must refuse until every row is checked."""

import csv

import pytest

from trial import generate, settings, spotcheck
from trial.ledger import Stop


@pytest.fixture
def sheet(tmp_path, asked):
    spotcheck.write_sheet(tmp_path, asked, "seed", lambda group: tmp_path / generate.area(group.set_name) / "code" / group.name)
    return tmp_path / spotcheck.SHEET


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as file:
        return list(csv.DictReader(file))


def fill(path, verdict=lambda row: "correct"):
    table = rows(path)
    for row in table:
        row["verdict"] = verdict(row)
    with path.open("w", encoding="utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=spotcheck.COLUMNS)
        writer.writeheader()
        writer.writerows(table)


def test_sheet_holds_the_chosen_sample_with_what_a_checker_needs(sheet, tmp_path, asked):
    chosen = spotcheck.choose_spot_check(asked, "seed")
    table = rows(sheet)
    assert [row["id"] for row in table] == [q.id for q in chosen]
    assert len(table) == sum(settings.SPOT_CHECK.values())
    for row, question in zip(table, chosen, strict=True):
        assert (row["question"], row["expected_answer"], row["verdict"]) == (question.text, question.answer, "")
        assert row["source"] == (question.source or "NONE")
        assert row["code_folder"].startswith(str(tmp_path))


def test_sheet_is_never_replaced(sheet, tmp_path, asked):
    with pytest.raises(FileExistsError):
        spotcheck.write_sheet(tmp_path, asked, "seed", lambda group: tmp_path / generate.area(group.set_name) / "code" / group.name)


def test_unchecked_sheet_refuses_the_freeze(sheet, tmp_path):
    with pytest.raises(Stop, match="not checked"):
        spotcheck.require_all_correct(tmp_path)


def test_fully_correct_sheet_allows_the_freeze(sheet, tmp_path):
    fill(sheet)
    spotcheck.require_all_correct(tmp_path)


def test_a_wrong_question_refuses_the_freeze_and_names_it(sheet, tmp_path):
    first = rows(sheet)[0]["id"]
    fill(sheet, lambda row: "wrong" if row["id"] == first else "correct")
    with pytest.raises(Stop, match=first):
        spotcheck.require_all_correct(tmp_path)


@pytest.mark.parametrize("change", ["unknown verdict", "row removed"])
def test_a_damaged_sheet_refuses_the_freeze(sheet, tmp_path, change):
    fill(sheet, lambda row: "maybe" if change == "unknown verdict" else "correct")
    if change == "row removed":
        table = rows(sheet)[1:]
        with sheet.open("w", encoding="utf-8", newline="") as file:
            writer = csv.DictWriter(file, fieldnames=spotcheck.COLUMNS)
            writer.writeheader()
            writer.writerows(table)
    with pytest.raises(Stop):
        spotcheck.require_all_correct(tmp_path)


def test_missing_sheet_refuses_the_freeze(tmp_path):
    with pytest.raises(Stop, match="spot-check"):
        spotcheck.require_all_correct(tmp_path)
