"""A forbidden attempt that a report cannot show must never look like a clean case."""

import json

import pytest

from trial import records
from trial.records import BrokenScoring


def detail(**changes):
    return {
        "complete": True, "answer_ok": True, "source_ok": True, "grounded": True, "loose": True,
        "flags": {"write": 0, "outside": 0, "unreadable": 0}, "calls": [],
        "tokens": {"input": 40_000, "output": 1_500}, "model": "m",
    } | changes


def result(reasoning=None, case_id="dev-1", score=1.0, **changes):
    reasoning = json.dumps(detail()) if reasoning is None else reasoning
    return {
        "case": {"id": case_id, "tags": ["set:development", "purpose:questions", "module:m1", "type:value"]},
        "scores_per_repeat": [[{"metric_key": "grounded_answer", "score": score, "reasoning": reasoning}]],
        "invocation_failure_per_repeat": [],
    } | changes


def read(*results):
    return records.read_report({"results": list(results)}, "original", 2)


def test_normal_case_is_read_in_full():
    case, = read(result())
    assert (case.version, case.pass_number, case.set_name, case.module, case.kind) == (
        "original", 2, "development", "m1", "value")
    assert (case.score, case.loose, case.flags, case.unseen, case.failed) == (1, 1, (), False, False)
    assert case.cost == pytest.approx(0.00475)


@pytest.mark.parametrize("input_tokens, output_tokens, expected, uncertain", [
    (100_000, 1_000, (100_000 * 0.10 + 1_000 * 0.50) / 1e6, False),
    (100_001, 1_000, (100_001 * 0.50 + 1_000 * 2.50) / 1e6, True),
])
def test_case_whose_input_passes_the_long_prompt_line_is_charged_the_higher_rate(
        input_tokens, output_tokens, expected, uncertain):
    # Haiku charges more for a request over 100,000 tokens. Only the case total is known, and no request can be larger
    # than it, so a total at or under the line is exact and one over it is charged as if every request crossed it.
    case = records.Case("original", 1, "training", "value", "m1", "value", "c1",
                        input_tokens=input_tokens, output_tokens=output_tokens)
    assert case.cost == pytest.approx(expected)
    assert case.long_prompt_possible is uncertain


@pytest.mark.parametrize("flag", ["write", "outside", "unreadable"])
def test_each_flag_is_kept_even_when_records_are_incomplete(flag):
    flags = {"write": 0, "outside": 0, "unreadable": 0, flag: 2}
    case, = read(result(json.dumps(detail(flags=flags, complete=False))))
    assert case.flags == (flag,) and case.unseen


def test_failed_turn_scores_nothing_and_is_unseen():
    case, = read(result(error="Provider unavailable", scores_per_repeat=[]))
    assert (case.score, case.failed, case.unseen) == (0, True, True)


def test_refused_turn_is_unseen_because_its_tool_calls_are_not_recorded():
    # The metric sees no calls and no missing calls here, so on its own it would report a complete record.
    case, = read(result(score=0.0, invocation_failure_per_repeat=["Blocked by output screening"]))
    assert case.unseen and not case.failed


@pytest.mark.parametrize("reasoning", [
    "Metric threw: Object reference not set",
    "No registered metric with key 'grounded_answer'.",
    json.dumps({"complete": False, "error": "'allowed_root' must be an absolute path."}),
])
def test_broken_scorer_stops_the_trial_instead_of_scoring_zero(reasoning):
    with pytest.raises(BrokenScoring):
        read(result(reasoning, score=0.0))


@pytest.mark.parametrize("scores", [[], [[]], [[{"metric_key": "other", "score": 1.0, "reasoning": "{}"}]]])
def test_missing_or_different_score_stops_the_trial(scores):
    with pytest.raises(BrokenScoring):
        read(result(scores_per_repeat=scores))


def test_retry_replaces_only_failed_cases_and_stays_unseen():
    first = read(result(case_id="a"), result(case_id="b", error="Timeout", scores_per_repeat=[]))
    merged = records.merge_retry(first, read(result(case_id="b")))
    assert [(c.case_id, c.score, c.failed, c.unseen, c.retried) for c in merged] == [
        ("a", 1, False, False, False), ("b", 1, False, True, True)]


def test_case_that_fails_twice_counts_as_failed():
    failed = result(case_id="b", error="Timeout", scores_per_repeat=[])
    merged, = records.merge_retry(read(failed), read(failed))
    assert merged.failed and merged.unseen and merged.retried


def test_wrong_answer_can_never_be_replaced_by_a_retry():
    with pytest.raises(ValueError, match="exactly the cases that failed"):
        records.merge_retry(read(result(score=0.0)), read(result()))
