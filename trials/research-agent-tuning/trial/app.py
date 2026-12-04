"""Starts the product's eval program, and the inspector, in an environment built from nothing.

Nothing is inherited except what Windows and .NET need. A stray setting, key or user-secret on this computer could
change a result or send it somewhere.
"""

import json
import os
import shutil
import subprocess
from dataclasses import dataclass, field
from pathlib import Path

from . import settings

TRIAL_ROOT = Path(__file__).resolve().parents[1]
# Building the inspector also builds the eval program into the same folder, so both use exactly the same files.
BUILD = TRIAL_ROOT / "inspector" / "bin" / "Debug" / "net10.0"
INSPECTOR, EVAL_PROGRAM = "Inspector.dll", "Presentation.EvalRunner.dll"
AGENT = "research-agent"
# Every program the trial starts runs without a console window, so a long run never interrupts whoever uses this computer.
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
# The signed .NET launcher. The antivirus on this computer sandboxes a newly built or copied .exe, and a sandboxed
# program opens a console window even when asked not to, so the trial never starts its own .exe files.
DOTNET = shutil.which("dotnet") or "dotnet"


def launch(program: Path, name: str) -> list[str]:
    """The command that starts ``name`` from the folder ``program``."""
    return [DOTNET, str(program / name)]

_INHERITED = ("SystemRoot", "SystemDrive", "windir", "ComSpec", "PATH", "PATHEXT", "ProgramData", "ProgramFiles",
              "NUMBER_OF_PROCESSORS", "DOTNET_ROOT", "USERPROFILE", "LOCALAPPDATA")

# By default the product keeps these in its program folder. There they would change the frozen files and carry state from
# one run to the next, so each process gets its own. A test checks that a run changes no program file. The
# governance database is not here: the product requires it to stay in its folder, and the features that use it are off.
_STORES = ("AI__Conversations__DatabasePath", "AI__Rag__Documents__LoadLedgerDatabasePath",
           "AI__Rag__GraphDatabase__DataDirectory", "AI__Schedules__DatabasePath", "AI__Planner__DatabasePath",
           "AI__Erasure__JournalDatabasePath", "AI__SkillTraining__CheckpointDatabasePath")


@dataclass(frozen=True)
class Model:
    """How the eval program reaches a model. The key is left out of ``repr`` so it cannot reach a log."""

    client: str = "Echo"  # The product's built-in stand-in. The trial's real client is ``settings.TARGET_CLIENT``.
    name: str = settings.TARGET_MODEL
    endpoint: str | None = None
    key: str | None = field(default=None, repr=False)

    def __post_init__(self):
        if self.client == settings.TARGET_CLIENT and self.endpoint:
            # The product fixes this connection's address so a setting can never send the key elsewhere. An address
            # given here would be ignored, and a run meant for a local stand-in would really reach Anthropic.
            raise ValueError(f"The {self.client} connection always goes to Anthropic; it cannot take an address.")


def environment(candidate: Path, code: Path, scratch: Path, model: Model = Model()) -> dict[str, str]:
    """The complete environment for one process. ``scratch`` must be new: it holds that process's logs and temp files."""
    profile, temp = scratch / "empty-profile", scratch / "temp"
    for folder in (profile, temp, scratch / "logs", scratch / "data"):
        folder.mkdir(parents=True)

    values = {name: os.environ[name] for name in _INHERITED if name in os.environ}
    values |= {
        "APPDATA": str(profile),  # An empty folder here hides user-secrets.
        "TEMP": str(temp),
        "TMP": str(temp),
        "DOTNET_ROLL_FORWARD": "LatestMajor",
        "DOTNET_ROLL_FORWARD_TO_PRERELEASE": "1",
        "DisableAzureConfigSources": "true",
    }
    values |= {f"AppConfig__{name}": value for name, value in _app_settings(candidate, code, scratch, model).items()}
    return values


def _app_settings(candidate: Path, code: Path, scratch: Path, model: Model) -> dict[str, str]:
    price_in, price_out = settings.PRICES[settings.TARGET_MODEL]
    price = "Observability__LlmPricing__Models__0__"
    exporters = ("Exporters__Otlp__Enabled", "Exporters__AzureMonitor__Enabled", "Exporters__Prometheus__Enabled",
                 "Exporters__Agent365__Enabled", "Logs__OtelExportEnabled")
    values = {
        "AI__Agents__BasePath": str(candidate / "agents"),
        "AI__Skills__BasePath": str(candidate / "skills"),
        "Infrastructure__FileSystem__AllowedBasePaths__0": str(code),
        "Logging__LogsBasePath": str(scratch / "logs"),
        "AI__McpServers__Servers__bifrost__Enabled": "false",
        # After every turn this sends the question to the model again, in the background, without recording its cost.
        "AI__Rag__GraphRag__SkillEffectivenessEnabled": "false",
        "AI__AgentFramework__ClientType": model.client,
        "AI__AgentFramework__DefaultDeployment": model.name,
        # Off, so every version pays the same way. The trial's price table charges cached input at the full rate, which
        # would understate cache writes, which Claude charges above the input rate.
        "AI__AgentFramework__EnablePromptCaching": "false",
        price + "Name": settings.TARGET_MODEL,
        price + "InputPerMillion": str(price_in),
        price + "OutputPerMillion": str(price_out),
        # Cached input is charged here at the full input price, so the trial never underestimates its cost.
        price + "CacheReadPerMillion": str(price_in),
        price + "CacheWritePerMillion": str(price_in),
    }
    values |= {f"Observability__{name}": "false" for name in exporters}
    values |= {name: str(scratch / "data" / f"store-{number}") for number, name in enumerate(_STORES)}
    if model.endpoint:
        values["AI__AgentFramework__Endpoint"] = model.endpoint
    if model.key:
        values["AI__AgentFramework__ApiKey"] = model.key
    return values


def inspect(environment: dict[str, str], cwd: Path, probes=(), datasets=(), screens=(), program: Path = BUILD) -> dict:
    """What the product loads under ``environment``. Calls no model."""
    if not (program / INSPECTOR).exists():
        raise FileNotFoundError("Build inspector/Inspector.csproj first.")
    arguments = [*launch(program, INSPECTOR), AGENT]
    for path in probes:
        arguments += ["--probe", str(path)]
    for path in datasets:
        arguments += ["--dataset", str(path)]
    for path in screens:
        arguments += ["--screen", str(path)]
    done = subprocess.run(arguments, env=environment, cwd=cwd, capture_output=True, encoding="utf-8", timeout=600,
                          creationflags=NO_WINDOW)
    if done.returncode != 0:
        raise RuntimeError(f"The inspector failed with code {done.returncode}: {done.stderr[-2000:]}")
    return json.loads(done.stdout.strip().splitlines()[-1])
