"""The trial's own spending record. It only ever grows, never resets, and stops work before a limit can be passed.

Each piece of work reserves its allowance first and records its real cost afterwards. If it is interrupted, the whole
allowance stays counted, because nobody knows what it spent.
"""

import json
import os
import re
import uuid
from datetime import datetime, timezone
from pathlib import Path

from . import settings

LIMITS = {"target": settings.TARGET_LIMIT, "tuner": settings.TUNER_LIMIT}


class Stop(Exception):
    """Work must not go on. A person has to look first."""


def utc_now() -> datetime:
    """The current time. Dates use UTC so a change of local time cannot move a month's end."""
    return datetime.now(timezone.utc)


class Ledger:
    """A spending record kept in one file, with one JSON entry per line."""

    def __init__(self, path: Path, now=utc_now):
        self._path = path
        self._now = now

    def entries(self) -> list[dict]:
        """Every entry so far. A damaged file is an error: guessing could hide spending."""
        if not self._path.exists():
            return []
        try:
            entries = [json.loads(line) for line in self._path.read_text(encoding="utf-8").splitlines()]
            for entry in entries:
                entry["id"], entry["time"], entry["work"], LIMITS[entry["account"]], float(entry["usd"])
        except (ValueError, KeyError, TypeError):
            raise Stop(f"The spending record is damaged: {self._path}") from None
        return entries

    def spent(self, account: str | None = None, work: str = "") -> float:
        """Spending so far, with unsettled work at its full allowance. ``work`` limits it to names that start with it."""
        amounts = {}
        for entry in self.entries():
            if account in (None, entry["account"]) and entry["work"].startswith(work):
                amounts[entry["id"]] = entry["usd"]  # A settled cost comes later, so it replaces the allowance.
        return sum(amounts.values())

    def left(self, account: str) -> float:
        """What can still be spent on an account, within both its own limit and the trial's."""
        return min(LIMITS[account] - self.spent(account), settings.TOTAL_LIMIT - self.spent())

    def reserve(self, account: str, work: str, allowance: float) -> str:
        """Counts an allowance before the work starts, and returns its id. Raises ``Stop`` if it might not fit."""
        self._check_date()
        if allowance <= 0:
            raise ValueError("An allowance must be more than zero.")
        if allowance > self.left(account):
            raise Stop(f"{work} might pass a spending limit: it needs ${allowance:.2f}, and ${self.left(account):.2f} "
                       f"is left for the {account} account.")
        return self._add(uuid.uuid4().hex, account, work, allowance)

    def settle(self, reservation: str, cost: float) -> None:
        """Replaces an allowance with the real cost, even if that was higher."""
        mine = [entry for entry in self.entries() if entry["id"] == reservation]
        if len(mine) != 1 or cost < 0:
            raise ValueError("Each reservation is settled exactly once, with a cost of zero or more.")
        self._add(reservation, mine[0]["account"], mine[0]["work"], cost)

    def rewrite_allowance(self, work: str) -> float:
        """The most a rewrite may spend: what is left of its own cap, within what the coding agent has left.

        ``work`` is ``one-shot`` or ``tuning-run-N``. Its spending is recorded under ``<work>/...``, so a tuning run's
        cap covers all of its rounds. Raises ``Stop`` when less than a cent is left.
        """
        if work == "one-shot":
            cap = settings.ONE_SHOT_LIMIT
        elif re.fullmatch(r"tuning-run-\d+", work):
            cap = settings.TUNING_RUN_LIMIT
        else:
            raise ValueError(f"{work} is not a rewrite.")
        left = min(cap - self.spent("tuner", f"{work}/"), self.left("tuner"))
        if left < 0.01:
            raise Stop(f"{work} has used its ${cap:.2f} cap, or the coding agent's limit.")
        return left

    def require_stage3(self) -> None:
        """Raises ``Stop`` unless there is enough left for the whole final test."""
        if (left := self.left("target")) < settings.STAGE3_RESERVE:
            raise Stop(f"Stage 3 needs ${settings.STAGE3_RESERVE:.2f}, and ${left:.2f} is left.")

    def _check_date(self) -> None:
        today = self._now().date().isoformat()
        if today < settings.EARLIEST_PAID_DATE:
            raise Stop(f"Paid work cannot start before {settings.EARLIEST_PAID_DATE}.")
        if {entry["time"][:7] for entry in self.entries()} - {today[:7]}:
            raise Stop("The month has changed since paid work started, so the monthly limits have reset.")

    def _add(self, identifier: str, account: str, work: str, usd: float) -> str:
        entry = {"id": identifier, "time": self._now().isoformat(), "account": account, "work": work, "usd": usd}
        self._path.parent.mkdir(parents=True, exist_ok=True)
        with self._path.open("a", encoding="utf-8", newline="\n") as file:
            file.write(json.dumps(entry) + "\n")
            file.flush()
            os.fsync(file.fileno())  # A crash straight after this must not lose the entry.
        return identifier
