"""The agent must be able to see every answer and source through the product's filters on tool output."""

import pytest

from trial import agent_view, corpus, generate, questions
from trial.agent_view import Hidden
from trial.questions import Question

FILES = {
    "src/Limits.cs": "public static class Limits\n{\n    public const int MaxOrders = 417;\n}\n",
    "src/Other.cs": "public static class Other\n{\n}\n",
}
VALUE = Question("g-m1-1", "g-m1", "value", "Limits", "MaxOrders", "text", "417", "src/Limits.cs")


def clean_screens(files=FILES, asked=(VALUE,)):
    """What the tool returns when no filter changes anything."""
    screens = {f"read:{path}": {"ok": True, "raw": text, "screened": text} for path, text in files.items()}
    for question in asked:
        hit = f"{question.source}:3: {question.concept} = {question.answer};" if question.source else "No matches found."
        screens[f"search:{question.id}"] = {"ok": True, "raw": hit, "screened": hit}
    return screens


def test_requests_read_every_file_and_search_each_name():
    made = agent_view.requests(FILES, [VALUE])
    assert {r["id"] for r in made} == {"read:src/Limits.cs", "read:src/Other.cs", "search:g-m1-1"}
    search = next(r for r in made if r["operation"] == "search")
    assert search["parameters"] == {"path": ".", "search_term": "MaxOrders"}


def test_nothing_changed_passes():
    agent_view.check(FILES, [VALUE], clean_screens())


def test_hidden_value_is_refused():
    screens = clean_screens()
    screens["read:src/Limits.cs"]["screened"] = FILES["src/Limits.cs"].replace("417", "[REDACTED:phone]")
    with pytest.raises(Hidden, match="g-m1-1"):
        agent_view.check(FILES, [VALUE], screens)


def test_unrelated_change_in_the_file_is_allowed():
    screens = clean_screens()
    screens["read:src/Other.cs"]["screened"] = "public static class Other\n{\n    [SANITIZED:injection]\n}\n"
    agent_view.check(FILES, [VALUE], screens)


def test_failed_read_is_refused():
    screens = clean_screens()
    screens["read:src/Other.cs"]["ok"] = False
    with pytest.raises(Hidden, match="could not read"):
        agent_view.check(FILES, [VALUE], screens)


def test_source_hidden_from_search_results_is_refused():
    screens = clean_screens()
    screens["search:g-m1-1"]["screened"] = "src/[SANITIZED:injection]:3: MaxOrders = 417;"
    with pytest.raises(Hidden, match="hide its source"):
        agent_view.check(FILES, [VALUE], screens)


def test_search_that_never_finds_the_source_is_refused():
    screens = clean_screens()
    screens["search:g-m1-1"] |= {"raw": "No matches found.", "screened": "No matches found."}
    with pytest.raises(Hidden, match="does not find"):
        agent_view.check(FILES, [VALUE], screens)


def test_not_found_question_needs_no_search_hit():
    absent = Question("g-m1-2", "g-m1", "not_found", "Limits", "MinOrders", "text", questions.wording.NOT_FOUND, None)
    agent_view.check(FILES, [absent], clean_screens(asked=(absent,)))


@pytest.mark.xfail(strict=True, reason=(
    "Open fault, 3 Dec 2026: the hidden-encoded-text rule replaces names of 40+ letters (2 of 310 test-seed questions "
    "become unanswerable). Strict: once fixed, this passes, xfail reports it, and the marker must be removed."))
def test_every_test_seed_group_is_visible_through_the_real_filters(tmp_path):
    """The measurement for the path-hiding fault: every group, written and read back through the built program."""
    hidden = []
    for group in corpus.assign(corpus.find_modules(corpus.read_snapshot()), "test-open"):
        files, asked = questions.build(group, "test-sealed" if group.set_name == "sealed" else "test-open")
        generate._write_group(tmp_path, group, files, asked)
        try:
            agent_view.screen(tmp_path / generate.area(group.set_name) / "code" / group.name, files, asked, tmp_path)
        except Hidden as problem:
            hidden.append(str(problem))
    assert hidden == []
