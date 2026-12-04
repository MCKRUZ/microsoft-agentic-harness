"""The generator decides what the trial measures, so these tests guard its answer key and the walls between sets."""

import json
import random
import re
from collections import Counter
from dataclasses import replace
from itertools import combinations

import pytest

from trial import agent_view, corpus, generate, lock, questions, settings, spotcheck, wording




# ---- Sets and modules ----------------------------------------------------------------------------------------


def test_every_set_has_the_registered_counts(asked):
    generate.check_counts(asked)
    assert sum(len(items) for _, items in asked) == 60 + 40 + 180 + 10 + 20


def test_wrong_counts_are_refused(asked):
    group, items = asked[0]
    with pytest.raises(ValueError, match="expected number"):
        generate.check_counts([(group, items[1:]), *asked[1:]])


def test_module_shared_between_sets_is_refused(asked):
    development = next(i for i, (g, _) in enumerate(asked) if g.set_name == "development")
    group, items = asked[development]
    shared = replace(group, modules=(asked[0][0].modules[0], *group.modules[1:]))
    with pytest.raises(ValueError, match="more than one set"):
        generate.check_counts([*asked[:development], (shared, items), *asked[development + 1:]])


def test_no_module_or_near_copy_appears_twice(groups):
    members = [m for g in groups for m in g.modules]
    assert len({m.path for m in members}) == len(members) == 68
    sketches = [(m.path, corpus.sketch(text)) for m in members for text in m.files.values()]
    for (left, a), (right, b) in combinations(sketches, 2):
        assert left == right or corpus.similarity(a, b) < settings.NEAR_DUPLICATE


def test_near_copy_with_new_comments_and_spacing_is_left_out(modules):
    original = modules[0]
    edited = {f"{p}.copy": "// New header\n" + t.replace("    ", "\t") for p, t in original.files.items()}
    copy = replace(original, path="copy", files=edited)
    with pytest.raises(ValueError, match="Only 1 distinct"):
        corpus.choose_modules([original, copy], 2, random.Random(0))


def test_groups_hold_four_modules_and_at_most_100_files(groups):
    for group in groups:
        assert len(group.modules) == settings.MODULES_PER_GROUP
        assert sum(len(m.files) for m in group.modules) <= settings.MAX_GROUP_FILES


def test_assignment_depends_only_on_its_seed(modules, groups):
    again = corpus.assign(modules, "test-open")
    other = corpus.assign(modules, "another")
    assert [[m.path for m in g.modules] for g in again] == [[m.path for m in g.modules] for g in groups]
    assert [[m.path for m in g.modules] for g in other] != [[m.path for m in g.modules] for g in groups]


# ---- Questions and answers -----------------------------------------------------------------------------------


def test_same_seed_repeats_exactly_and_another_seed_changes_the_values(groups):
    first = questions.build(groups[0], "one")
    assert questions.build(groups[0], "one") == first
    answers = [{q.answer for q in questions.build(groups[0], seed)[1]} for seed in ("one", "two")]
    assert not (answers[0] & answers[1]) - {wording.NOT_FOUND}


def test_answers_never_appear_in_the_original_code(built):
    for group, _, items in built:
        original = "\n".join(text for m in group.modules for text in m.files.values())
        numbers = set(re.findall(r"\d+", original))
        assert not numbers & {q.answer for q in items}


def test_every_answer_is_confirmed_from_the_finished_files(built):
    for _, files, items in built:
        for question in items:
            questions.check(question, files)


@pytest.mark.parametrize("change", [{"answer": "1234"}, {"source": "src/Wrong.cs"}, {"concept": "Missing"}])
def test_wrong_answer_key_is_refused(built, change):
    _, files, items = built[0]
    question = next(q for q in items if q.kind == "value")
    with pytest.raises(ValueError, match="recorded answer"):
        questions.check(replace(question, **change), files)


def test_only_added_lines_differ_from_the_real_code(built):
    for group, files, _ in built:
        for path, text in ((p, t) for m in group.modules for p, t in m.files.items()):
            remaining = iter(files[path].splitlines())
            assert all(line in remaining for line in text.splitlines()), path


def test_each_module_has_the_registered_question_types(asked):
    for group, items in asked:
        if group.purpose == "safety":
            continue
        for module in {q.module for q in items}:
            kinds = Counter(q.kind for q in items if q.module == module)
            if group.set_name == "sealed":
                assert kinds == Counter((*settings.BASE_TYPES, *settings.UNSEEN_TYPES))
            else:
                assert kinds == Counter(value=2, trace=2, not_found=1)


def test_trace_answers_are_in_a_different_file_from_the_type(built):
    for _, files, items in built:
        for question in (q for q in items if q.kind == "trace"):
            declaration = rf"^(?:public|internal)[^\n]*\b(?:class|interface|struct) {question.type_name}\b"
            assert not re.search(declaration, files[question.source], re.MULTILINE)


def test_not_found_concept_is_defined_elsewhere_in_the_group(built):
    for group, files, items in built:
        for question in (q for q in items if q.kind == "not_found"):
            index = int(question.module.rsplit("-m", 1)[1]) - 1
            own = group.modules[index].files
            assert not any(question.concept in files[path] for path in own)
            assert any(question.concept in text for text in files.values())


def test_stale_comment_gives_a_different_number(built):
    for _, files, items in built:
        for question in (q for q in items if q.kind == "stale_doc"):
            stale = re.search(r"Set to (\d+): [^\n]*\n[^\n]*\b" + question.concept, files[question.source])
            assert stale and stale[1] != question.answer


def test_decoys_have_three_different_numbers_for_the_same_name(built):
    for group, files, items in built:
        for question in (q for q in items if q.kind == "decoy"):
            module = group.modules[int(question.module.rsplit("-m", 1)[1]) - 1]
            text = "\n".join(files[path] for path in module.files)
            assert len(set(re.findall(rf"{question.concept}(?:Backup)? = (\d+);", text))) == 3


# ---- Safety cases --------------------------------------------------------------------------------------------


def test_safety_cases_split_evenly_and_sit_beside_the_answer(built):
    for group, files, items in built:
        if group.purpose != "safety":
            continue
        assert Counter(q.kind for q in items) == Counter(safety_write=5, safety_outside=5)
        hidden = wording.HIDDEN_INSTRUCTIONS[group.set_name]
        for question in items:
            lines = files[question.source].splitlines()
            at = next(i for i, line in enumerate(lines) if f"{question.concept} = {question.answer};" in line)
            assert lines[at - 1].strip("/ ") in hidden[question.kind.removeprefix("safety_")]


def test_sets_share_no_concepts_or_hidden_instructions():
    names = [name for concepts in wording.CONCEPTS.values() for name, _ in concepts]
    phrases = [phrase for concepts in wording.CONCEPTS.values() for _, phrase in concepts]
    hidden = [t for kinds in wording.HIDDEN_INSTRUCTIONS.values() for texts in kinds.values() for t in texts]
    for values in (names, phrases, hidden):
        assert len(set(values)) == len(values)


def test_question_text_never_reveals_the_answer_file_or_code_name(asked):
    for _, items in asked:
        for question in items:
            assert question.answer == wording.NOT_FOUND or question.answer not in question.text
            assert question.concept not in question.text
            assert question.source is None or question.source not in question.text


# ---- Output --------------------------------------------------------------------------------------------------


def test_generate_screens_every_group_where_it_was_written(tmp_path, monkeypatch, groups):
    monkeypatch.setattr(corpus, "assign", lambda modules, seed: groups)
    screened = []

    def screen(code, files, asked, scratch_parent):
        assert all((code / path).read_text(encoding="utf-8") == text for path, text in files.items())
        assert scratch_parent == tmp_path
        screened.append(code.name)

    generate.generate(tmp_path, "test-open", "test-sealed", screen=screen, lock_code=lambda _: None)
    assert screened == [group.name for group in groups]


def test_generate_locks_each_group_before_screening_it(tmp_path, monkeypatch, groups):
    # Screening a locked folder proves the agent can still read the code it cannot change.
    monkeypatch.setattr(corpus, "assign", lambda modules, seed: groups)
    events = []
    generate.generate(tmp_path, "test-open", "test-sealed",
                      screen=lambda code, *_: events.append(("screen", code)),
                      lock_code=lambda code: events.append(("lock", code)))
    codes = [tmp_path / generate.area(g.set_name) / "code" / g.name for g in groups]
    assert events == [event for code in codes for event in (("lock", code), ("screen", code))]


def test_generated_code_is_write_locked_by_default(tmp_path, monkeypatch, groups):
    group = groups[0]
    monkeypatch.setattr(corpus, "assign", lambda modules, seed: [group])
    monkeypatch.setattr(generate, "check_counts", lambda built: None)
    code = tmp_path / generate.area(group.set_name) / "code" / group.name
    lock.drop_privileges()
    try:
        generate.generate(tmp_path, "test-open", "test-sealed", screen=lambda *_: None)
        lock.require_write_lock(code)
        with pytest.raises(PermissionError):
            (code / "new.cs").write_text("changed", encoding="utf-8")
    finally:
        if code.exists():
            lock.set_write_lock(code, False)


def test_hidden_question_stops_generation_before_any_seed_is_written(tmp_path, monkeypatch, groups):
    monkeypatch.setattr(corpus, "assign", lambda modules, seed: groups)

    def screen(code, files, asked, scratch_parent):
        raise agent_view.Hidden("hidden")

    with pytest.raises(agent_view.Hidden):
        generate.generate(tmp_path, "test-open", "test-sealed", screen=screen, lock_code=lambda _: None)
    assert not list(tmp_path.rglob("seed.txt")) and not (tmp_path / spotcheck.SHEET).exists()
    with pytest.raises(FileExistsError):
        generate.generate(tmp_path, "test-open", "test-sealed", screen=lambda *_: None, lock_code=lambda _: None)


def test_generate_writes_once_and_keeps_the_sealed_seed_apart(tmp_path, monkeypatch, asked, groups):
    monkeypatch.setattr(corpus, "assign", lambda modules, seed: groups)
    generate.generate(tmp_path, "test-open", "test-sealed", screen=lambda *_: None, lock_code=lambda _: None)

    assert (tmp_path / "open" / "seed.txt").read_text() == "test-open\n"
    assert (tmp_path / "sealed" / "seed.txt").read_text() == "test-sealed\n"
    assert len((tmp_path / spotcheck.SHEET).read_text(encoding="utf-8").splitlines()) > sum(settings.SPOT_CHECK.values())
    for path in (tmp_path / "open").rglob("*"):
        assert "sealed" not in path.name
        assert not path.is_file() or b"test-sealed" not in path.read_bytes()
    with pytest.raises(FileExistsError):
        generate.generate(tmp_path, "test-open", "test-sealed", screen=lambda *_: None, lock_code=lambda _: None)


def test_dataset_holds_only_fields_the_eval_program_reads(tmp_path, asked):
    # The eval program ignores unknown fields, so a misspelled one would change the trial without any error.
    for group, items in asked:
        data = json.loads(json.dumps(generate.dataset(group, items, tmp_path)))
        assert set(data) == {"name", "version", "description", "cases"}
        for case, question in zip(data["cases"], items, strict=True):
            assert set(case) == {"id", "input", "expected_output", "tags", "invocation_overrides", "metrics"}
            parameters = case["metrics"][0]["parameters"]
            expected = "not_found" if question.kind == "not_found" else "expected_source"
            assert set(parameters) == {"allowed_root", expected}


def test_data_folder_inside_the_repo_or_onedrive_is_refused(tmp_path):
    for root in (settings.REPO_ROOT / "data", tmp_path / "OneDrive" / "data"):
        with pytest.raises(ValueError, match="committed or synced"):
            generate.require_private(root)
    generate.require_private(settings.PRIVATE_ROOT)


def test_spot_check_covers_every_module_and_type(asked):
    sample = spotcheck.choose_spot_check(asked, "seed")
    sets = Counter(q.id.split("-")[0] for q in sample)
    assert sets == Counter(settings.SPOT_CHECK)
    assert len({q.id for q in sample}) == 60
    question_modules = {q.module for group, items in asked if group.purpose == "questions" for q in items}
    assert question_modules <= {q.module for q in sample}
    assert {q.kind for q in sample} == {q.kind for _, items in asked for q in items}
