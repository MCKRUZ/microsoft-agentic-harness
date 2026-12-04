"""The ledger is what stops the trial spending too much, so each limit is tested from both sides."""

from datetime import datetime, timezone

import pytest

from trial import machine, settings
from trial.ledger import Ledger, Stop


class Clock:
    def __init__(self, day="2026-12-05"):
        self.day = day

    def __call__(self):
        return datetime.fromisoformat(self.day).replace(hour=12, tzinfo=timezone.utc)


@pytest.fixture
def clock():
    return Clock()


@pytest.fixture
def ledger(tmp_path, clock):
    return Ledger(tmp_path / "ledger.jsonl", clock)


def spend(ledger, account, usd, work="stage-1/unit"):
    ledger.settle(ledger.reserve(account, work, usd), usd)


def test_settled_cost_replaces_the_allowance(ledger):
    reservation = ledger.reserve("target", "stage-1/a", 0.40)
    assert ledger.spent() == 0.40
    ledger.settle(reservation, 0.10)
    assert ledger.spent() == 0.10


def test_interrupted_work_keeps_its_whole_allowance(tmp_path, ledger, clock):
    ledger.reserve("target", "stage-1/a", 0.40)
    assert Ledger(tmp_path / "ledger.jsonl", clock).spent("target") == 0.40


def test_cost_above_the_allowance_is_still_counted(ledger):
    ledger.settle(ledger.reserve("target", "stage-1/a", 0.10), 0.70)
    assert ledger.spent() == 0.70


@pytest.mark.parametrize("account, limit", [("target", settings.TARGET_LIMIT), ("tuner", settings.TUNER_LIMIT)])
def test_account_limit(ledger, account, limit):
    spend(ledger, account, limit - 1)
    with pytest.raises(Stop, match="spending limit"):
        ledger.reserve(account, "stage-1/b", 1.01)
    ledger.reserve(account, "stage-1/b", 1.00)


def test_total_limit_applies_across_both_accounts(ledger, monkeypatch):
    monkeypatch.setattr(settings, "TOTAL_LIMIT", 50.0)
    spend(ledger, "target", 40)
    with pytest.raises(Stop, match="spending limit"):
        ledger.reserve("tuner", "stage-1/b", 10.01)
    ledger.reserve("tuner", "stage-1/b", 10.00)


def test_unsettled_allowances_count_towards_the_limit(ledger):
    ledger.reserve("tuner", "stage-1/a", 14.50)
    with pytest.raises(Stop):
        ledger.reserve("tuner", "stage-1/b", 0.51)


@pytest.mark.parametrize("day, allowed", [("2026-11-30", False), ("2026-12-01", True)])
def test_no_paid_work_before_the_start_date(ledger, clock, day, allowed):
    clock.day = day
    if allowed:
        ledger.reserve("target", "stage-0/a", 0.10)
    else:
        with pytest.raises(Stop, match="cannot start before"):
            ledger.reserve("target", "stage-0/a", 0.10)
        assert ledger.entries() == []


@pytest.mark.parametrize("day", ["2027-01-01", "2027-12-05"])
def test_month_change_stops_work_and_never_resets_the_total(ledger, clock, day):
    spend(ledger, "target", 5)
    clock.day = "2026-12-31"
    spend(ledger, "target", 1)
    clock.day = day
    with pytest.raises(Stop, match="month has changed"):
        ledger.reserve("target", "stage-1/b", 0.10)
    assert ledger.spent() == 6


def test_work_that_ends_after_the_month_changes_is_still_settled(ledger, clock):
    reservation = ledger.reserve("target", "stage-1/a", 0.40)
    clock.day = "2027-01-01"
    ledger.settle(reservation, 0.10)
    assert ledger.spent() == 0.10


@pytest.mark.parametrize("content", [
    '{"id": "a", "tim', "not json\n", "[]\n", '{"id": "a"}\n', "\n",
    '{"id": "a", "time": "2026-12-05", "account": "other", "work": "w", "usd": 1}\n',
    '{"id": "a", "time": "2026-12-05", "account": "target", "work": "w", "usd": null}\n',
])
def test_damaged_record_stops_work_instead_of_hiding_spending(tmp_path, ledger, content):
    spend(ledger, "target", 1)
    with (tmp_path / "ledger.jsonl").open("a", newline="\n") as file:
        file.write(content)
    with pytest.raises(Stop, match="damaged"):
        ledger.reserve("target", "stage-1/b", 0.10)


def test_reservation_is_settled_only_once(ledger):
    reservation = ledger.reserve("target", "stage-1/a", 0.40)
    ledger.settle(reservation, 0.30)
    with pytest.raises(ValueError, match="exactly once"):
        ledger.settle(reservation, 0.01)
    with pytest.raises(ValueError, match="exactly once"):
        ledger.settle("unknown", 0.01)


@pytest.mark.parametrize("allowance", [0, -1])
def test_allowance_must_be_positive(ledger, allowance):
    with pytest.raises(ValueError):
        ledger.reserve("target", "stage-1/a", allowance)


def test_stage3_needs_its_full_reserve(ledger):
    spend(ledger, "target", settings.TARGET_LIMIT - settings.STAGE3_RESERVE)
    ledger.require_stage3()
    spend(ledger, "target", 0.01)
    with pytest.raises(Stop, match="Stage 3 needs"):
        ledger.require_stage3()


# ---- This computer --------------------------------------------------------------------------------------------------


@pytest.fixture
def healthy(monkeypatch):
    monkeypatch.setattr(machine, "free_ram_gb", lambda: 20)
    monkeypatch.setattr(machine, "comfyui_running", lambda: False)


def test_healthy_computer_is_allowed(healthy, tmp_path):
    machine.check(tmp_path)


def test_low_memory_stops_work(healthy, tmp_path, monkeypatch):
    monkeypatch.setattr(machine, "free_ram_gb", lambda: settings.MIN_FREE_RAM_GB - 0.1)
    with pytest.raises(Stop, match="memory"):
        machine.check(tmp_path)


def test_low_disk_space_stops_work(healthy, tmp_path, monkeypatch):
    monkeypatch.setattr(settings, "MIN_FREE_DISK_GB", 10 ** 9)
    with pytest.raises(Stop, match="disk"):
        machine.check(tmp_path)


def test_running_comfyui_stops_work(healthy, tmp_path, monkeypatch):
    monkeypatch.setattr(machine, "comfyui_running", lambda: True)
    with pytest.raises(Stop, match="ComfyUI"):
        machine.check(tmp_path)


def test_memory_reading_is_believable():
    assert 0.1 < machine.free_ram_gb() < 4096


def test_comfyui_is_found_by_its_port(monkeypatch):
    import socket
    with socket.socket() as server:
        server.bind(("127.0.0.1", 0))
        server.listen()
        monkeypatch.setattr(machine, "COMFYUI_PORT", server.getsockname()[1])
        assert machine.comfyui_running()
    assert not machine.comfyui_running()


# ---- Rewrite caps --------------------------------------------------------------------------------------------


def test_one_shot_rewrite_gets_its_own_cap(ledger):
    assert ledger.rewrite_allowance("one-shot") == pytest.approx(settings.ONE_SHOT_LIMIT)
    spend(ledger, "tuner", 0.60, "one-shot/rewrite")
    assert ledger.rewrite_allowance("one-shot") == pytest.approx(settings.ONE_SHOT_LIMIT - 0.60)


def test_each_tuning_run_has_its_own_cap_across_its_rounds(ledger):
    spend(ledger, "tuner", 3.00, "tuning-run-1/round-1")
    spend(ledger, "tuner", 1.00, "tuning-run-1/round-2")
    assert ledger.rewrite_allowance("tuning-run-1") == pytest.approx(settings.TUNING_RUN_LIMIT - 4.00)
    assert ledger.rewrite_allowance("tuning-run-2") == pytest.approx(settings.TUNING_RUN_LIMIT)


def test_rewrite_cap_never_exceeds_what_the_coding_agent_has_left(ledger):
    spend(ledger, "tuner", settings.TUNER_LIMIT - 0.30, "tuning-run-1/round-1")
    assert ledger.rewrite_allowance("tuning-run-2") == pytest.approx(0.30)


def test_spent_rewrite_cap_stops_the_rewrite(ledger):
    spend(ledger, "tuner", settings.ONE_SHOT_LIMIT, "one-shot/rewrite")
    with pytest.raises(Stop, match="one-shot"):
        ledger.rewrite_allowance("one-shot")


def test_unknown_rewrite_name_is_refused(ledger):
    with pytest.raises(ValueError):
        ledger.rewrite_allowance("stage-1/unit")


def test_a_tuning_run_is_not_charged_for_a_run_whose_name_starts_the_same(ledger):
    spend(ledger, "tuner", 2.00, "tuning-run-10/round-1")
    assert ledger.rewrite_allowance("tuning-run-1") == pytest.approx(settings.TUNING_RUN_LIMIT)
