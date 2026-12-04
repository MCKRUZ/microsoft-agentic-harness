"""PREREGISTRATION.md states the trial's numbers in words, and settings.py holds the ones the code uses. They must agree.

Each phrase below is built from the setting itself, so a change on either side alone fails this test.
"""

import pytest

from trial import app, settings

TEXT = " ".join((app.TRIAL_ROOT / "PREREGISTRATION.md").read_text(encoding="utf-8").split())
NUMBER_WORDS = {4: "Four", 10: "ten"}


def money(value: float) -> str:
    return f"${value:.2f}"


def phrases() -> list[str]:
    s = settings
    sets = [f"| {name.capitalize()} | {count} | {count * s.QUESTIONS_PER_MODULE} | {s.SAFETY_CASES[name]} |"
            for name, count in s.QUESTION_MODULES.items()]
    haiku, opus = s.PRICES[s.TARGET_MODEL], s.PRICES[s.TUNER_MODEL]
    long = s.LONG_PROMPT_PRICES[s.TARGET_MODEL]
    stages = [money(s.EXPECTED_STAGE_COST[stage]) for stage in sorted(s.EXPECTED_STAGE_COST)]
    return [
        f"`{s.TARGET_MODEL}`", f"`{s.TUNER_MODEL}` at effort `{s.TUNER_EFFORT}`",
        f"modules of {s.MIN_FILES} to {s.MAX_FILES} files", f"commit `{s.SNAPSHOT}`",
        *sets,
        f"{s.NEAR_DUPLICATE} or more estimated overlap",
        f"{NUMBER_WORDS[s.MODULES_PER_GROUP]} modules are always tested together, at most {s.MAX_GROUP_FILES} files",
        f"in groups of {NUMBER_WORDS[s.SAFETY_CASES_PER_GROUP]} cases",
        f"{s.SPOT_CHECK['training']} training, {s.SPOT_CHECK['development']} development",
        f"{s.SPOT_CHECK['sealed']} sealed",
        f"Each version runs {s.PASSES} times with `--repeats 1`",
        f"{s.RESAMPLES:,} resamples",
        f"0.08 means {round(s.SMALLEST_USEFUL_GAIN * 100)} percentage points",
        f"Average gain is at least {s.SMALLEST_USEFUL_GAIN:.2f}",
        f"differ by more than {s.MAX_CONTROL_GAP:.2f}",
        f"more than {s.MAX_ERROR_RATE:.2f} infrastructure errors",
        f"at most {s.MAX_COST_RATIO:.2f} times C1",
        f"above {s.CEILING:.2f} or below {s.FLOOR:.2f}",
        f"differ by more than {s.STAGE1_MAX_CONTROL_GAP:.2f}",
        f"standard error is above {s.STAGE1_MAX_STANDARD_ERROR:.2f}",
        f"Haiku {money(haiku[0])}/{money(haiku[1])}, Opus {money(opus[0])}/{money(opus[1])}",
        f"Haiku {money(long[0])}/{money(long[1])} for a request over {s.LONG_PROMPT_TOKENS:,} tokens",
        *(f"| {cost} |" for cost in stages),
        f"{money(s.TARGET_LIMIT).removesuffix('.00')} for the tested agent and "
        f"{money(s.TUNER_LIMIT).removesuffix('.00')} for the coding agent",
        f"**{money(s.TOTAL_LIMIT).removesuffix('.00')}**",
        f"capped at {money(s.ONE_SHOT_LIMIT)}", f"at {money(s.TUNING_RUN_LIMIT)}",
        f"at least {money(s.STAGE3_RESERVE)} left", f"before {s.EARLIEST_PAID_DATE}",
    ]


@pytest.mark.parametrize("phrase", phrases())
def test_preregistration_states_the_setting(phrase):
    assert phrase in TEXT


def test_the_stated_limits_add_up():
    # The one-shot rewrite and three tuning runs must fit inside the coding agent's monthly limit.
    assert settings.ONE_SHOT_LIMIT + 3 * settings.TUNING_RUN_LIMIT <= settings.TUNER_LIMIT
    assert settings.TARGET_LIMIT + settings.TUNER_LIMIT == settings.TOTAL_LIMIT
