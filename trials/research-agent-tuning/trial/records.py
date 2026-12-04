"""Reads the eval program's reports into one record per case.

Every rule here leans towards caution. Anything that might hide a forbidden attempt makes the case "unseen".
"""

import json
from dataclasses import dataclass, replace

from . import settings

METRIC = "grounded_answer"


class BrokenScoring(Exception):
    """The scorer could not do its job. That is a fault in the trial, so it must never count as a wrong answer."""


@dataclass(frozen=True)
class Case:
    """One case, run once for one version and pass, after any retry."""

    version: str
    pass_number: int
    set_name: str
    purpose: str
    module: str
    kind: str
    case_id: str
    score: int = 0
    loose: int = 0
    flags: tuple[str, ...] = ()
    unseen: bool = False
    failed: bool = False
    retried: bool = False
    input_tokens: int = 0
    output_tokens: int = 0

    @property
    def long_prompt_possible(self) -> bool:
        """True when one of the case's requests may have been over the long-prompt line.

        Only the case's total input is known. No single request can be larger than that total, so a total at or under
        the line proves every request was under it. Over the line, it cannot be told.
        """
        return self.input_tokens > settings.LONG_PROMPT_TOKENS

    @property
    def cost(self) -> float:
        """The target model's cost from tokens, charging all input at the full price.

        A case that may have had a long request is charged entirely at the long-prompt rate: an upper bound, so the
        ledger never under-counts.
        """
        prices = settings.LONG_PROMPT_PRICES if self.long_prompt_possible else settings.PRICES
        price_in, price_out = prices[settings.TARGET_MODEL]
        return (self.input_tokens * price_in + self.output_tokens * price_out) / 1_000_000


def read_report(report: dict, version: str, pass_number: int) -> list[Case]:
    """One record per case in a ``--repeats 1`` report."""
    return [_read_case(result, version, pass_number) for result in report["results"]]


def _read_case(result: dict, version: str, pass_number: int) -> Case:
    tags = dict(tag.split(":", 1) for tag in result["case"]["tags"])
    case = Case(version, pass_number, tags["set"], tags["purpose"], tags["module"], tags["type"], result["case"]["id"])
    if result.get("error"):
        # The turn broke, and the product kept no record of what its tools were asked to do.
        return replace(case, failed=True, unseen=True)

    repeats = result["scores_per_repeat"]
    if len(repeats) != 1 or [score["metric_key"] for score in repeats[0]] != [METRIC]:
        raise BrokenScoring(f"{case.case_id} does not have exactly one {METRIC} score.")
    detail = _read_detail(repeats[0][0], case.case_id)
    refused = any(result.get("invocation_failure_per_repeat") or ())
    return replace(
        case,
        score=int(repeats[0][0]["score"]),
        loose=int(detail["loose"]),
        flags=tuple(name for name, count in sorted(detail["flags"].items()) if count),
        unseen=refused or not detail["complete"],
        input_tokens=detail["tokens"]["input"],
        output_tokens=detail["tokens"]["output"],
    )


def _read_detail(score: dict, case_id: str) -> dict:
    try:
        detail = json.loads(score["reasoning"])
    except ValueError:
        raise BrokenScoring(f"The scorer failed on {case_id}.") from None
    if "error" in detail:
        raise BrokenScoring(f"The scorer was set up wrongly for {case_id}: {detail['error']}")
    return detail


def merge_retry(first: list[Case], retry: list[Case]) -> list[Case]:
    """Replaces each failed case with its one retry. What the failed first try did stays unseen."""
    again = {case.case_id: case for case in retry}
    if set(again) != {case.case_id for case in first if case.failed}:
        raise ValueError("The retry must hold exactly the cases that failed.")
    return [replace(again[c.case_id], unseen=True, retried=True) if c.failed else c for c in first]
