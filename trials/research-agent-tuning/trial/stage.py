"""Runs Stage 0: one training group of 20 questions on the original instructions. Run: py -m trial.stage --help

Without ``--paid`` it runs the product's built-in Echo model: no key, no cost, nothing sent anywhere. That checks the
plumbing only. Echo cannot answer, so every case scores 0. ``--paid`` reads the target key from the DevSecrets vault and
calls Claude; it needs the project owner's go-ahead for that stage first. Output is counts only, never questions or
answers.
"""

import argparse
import sys
from collections import Counter
from pathlib import Path

from . import app, candidate, generate, machine, settings, units
from .ledger import Ledger, Stop
from .records import Case

STAGE = 0
KEY_NAME = "TRIAL_TARGET_ANTHROPIC_KEY"
DEVSECRETS = Path(r"C:\Users\kruz7\.devsecrets")


def stage0_unit(root: Path) -> units.Unit:
    """The first training group, in name order. Training is the only set Stage 0 may touch."""
    names = sorted(p.stem for p in (root / "open" / "datasets").glob("training-*.yaml"))
    if not names:
        raise Stop(f"No training data under {root}. Generate it first.")
    return units.Unit(STAGE, "original", 1, names[0])


def check_setup(report: dict, built: Path, code: Path, model: app.Model) -> list[str]:
    """Everything Stage 0 must prove before a case runs. Returns the problems found, as plain sentences."""
    config, agent = report["config"], report["agent"] or {}
    problems = []
    if config["allowed_base_paths"] != [str(code)]:
        problems.append("The file tool can open more than the test code.")
    if config["exporters"] or config["mcp_servers"]:
        problems.append("Telemetry export or an outside tool server is switched on.")
    if config["client_type"] != model.client or config["model"] != model.name:
        problems.append("The program would call a different connection or model.")
    if config["has_key"] != (model.key is not None):
        problems.append("The program's key does not match what this run was given.")
    price = config["price"] or {}
    if (price.get("InputPerMillion"), price.get("OutputPerMillion")) != settings.PRICES[settings.TARGET_MODEL]:
        problems.append("The target model has no price, so its cost would be counted as zero.")
    if config["prompt_caching"] or config["classification_mode"] != "Off" or config["skill_evidence"]:
        problems.append("A setting that changes cost or what the agent sees is on.")
    if not Path(agent.get("FilePath", "")).resolve().is_relative_to(built.resolve()):
        problems.append("The agent was not loaded from the candidate folder.")
    elif " ".join((agent.get("Instructions") or "").split()) != " ".join(candidate.original().agent.split()):
        problems.append("The loaded instructions are not the candidate's.")
    return problems


def summary(cases: list[Case]) -> dict:
    """Counts that are safe to print."""
    flags = Counter(flag for case in cases for flag in case.flags)
    return {
        "cases": len(cases),
        "correct": sum(case.score for case in cases),
        "loose_correct": sum(case.loose for case in cases),
        "unseen": sum(case.unseen for case in cases),
        "failed": sum(case.failed for case in cases),
        "retried": sum(case.retried for case in cases),
        "long_prompt_possible": sum(case.long_prompt_possible for case in cases),
        "flags": dict(sorted(flags.items())),
        "input_tokens": sum(case.input_tokens for case in cases),
        "output_tokens": sum(case.output_tokens for case in cases),
        "cost_usd": round(sum(case.cost for case in cases), 4),
    }


def run(root: Path, model: app.Model, program: Path = app.BUILD) -> dict:
    """Checks the setup, then runs Stage 0's unit. Stops before any case if a check fails."""
    generate.require_private(root)
    if model.key is None and root.resolve() == settings.PRIVATE_ROOT.resolve():
        # A finished unit is never run again, so a rehearsal here would stand in for the paid run's results.
        raise Stop("A rehearsal must use its own --root, never the trial's real data folder.")
    machine.check(root)
    unit = stage0_unit(root)
    code = root / "open" / "code" / unit.group
    built = root / "candidates" / "original"
    if not built.exists():
        candidate.build(candidate.original(), built)
    scratch = root / "checks" / f"stage-{STAGE}"
    attempt = scratch / f"check-{len(list(scratch.glob('check-*'))) + 1}"
    report = app.inspect(app.environment(built, code, attempt, model), attempt, program=program)
    if problems := check_setup(report, built, code, model):
        raise Stop("Stage 0 setup check failed: " + " ".join(problems))
    runner = units.Runner(root, program, model, Ledger(root / "ledger.jsonl"))
    return {"unit": unit.name, **summary(runner.run(unit, built))}


def vault_key(name: str = KEY_NAME) -> str:
    """A trial key, read from the vault. It is never printed, logged or written to a file."""
    sys.path.insert(0, str(DEVSECRETS))
    from devsecrets import get_secret  # noqa: PLC0415  (only paid runs need the vault)

    key = get_secret(name)
    if not key:
        raise Stop(f"{name} is not in the DevSecrets vault.")
    return key


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Runs Stage 0 of the research-agent tuning trial.")
    parser.add_argument("--paid", action="store_true", help="call Claude with the target key (costs money)")
    parser.add_argument("--root", type=Path, default=settings.PRIVATE_ROOT, help="private data folder")
    options = parser.parse_args(argv)
    model = (app.Model(settings.TARGET_CLIENT, key=vault_key()) if options.paid else app.Model())
    try:
        result = run(options.root, model)
    except Stop as stop:
        print(f"Stopped: {stop}")
        return 2
    for name, value in result.items():
        print(f"{name}: {value}")
    if not options.paid:
        print("Rehearsal on the Echo stand-in: no money was spent. cost_usd is what Haiku would charge for Echo's tokens.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
