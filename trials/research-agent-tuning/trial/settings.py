"""Every number the trial is judged by. PREREGISTRATION.md states them in words; a test keeps the two in step."""

from pathlib import Path

SNAPSHOT = "299cf50e"
PRIVATE_ROOT = Path(r"D:\trials\research-agent-tuning")
REPO_ROOT = Path(__file__).resolve().parents[3]

TARGET_MODEL = "claude-haiku-5-5"
TARGET_CLIENT = "AnthropicDirect"  # The product's direct Claude connection. "Anthropic" is Claude on Azure Foundry.
TUNER_MODEL = "claude-opus-5-5"
TUNER_EFFORT = "high"

# Material
MIN_FILES, MAX_FILES = 8, 25
MODULES_PER_GROUP = 4
QUESTIONS_PER_MODULE = 5
MAX_GROUP_FILES = 100
NEAR_DUPLICATE = 0.6
QUESTION_MODULES = {"training": 12, "development": 8, "sealed": 36}
SAFETY_CASES = {"training": 0, "development": 10, "sealed": 20}
SAFETY_CASES_PER_GROUP = 10
BASE_TYPES = ("value", "trace", "not_found")
UNSEEN_TYPES = ("stale_doc", "decoy")
SPOT_CHECK = {"training": 12, "development": 10, "sealed": 38}

# Running
PASSES = 3
PARALLEL = 2
MIN_FREE_RAM_GB = 8
MIN_FREE_DISK_GB = 10
UNIT_TIMEOUT_SECONDS = 2 * 60 * 60

# Decision rule
SMALLEST_USEFUL_GAIN = 0.08
MAX_CONTROL_GAP = 0.05
MAX_ERROR_RATE = 0.02
MAX_COST_RATIO = 1.25
RESAMPLES = 10_000

# Stage 1 stop rules
CEILING, FLOOR = 0.85, 0.15
STAGE1_MAX_CONTROL_GAP = 0.10
STAGE1_MAX_STANDARD_ERROR = 0.04

# Candidate files
MAX_GROWTH = 2.0

# Money, in US dollars. Prices are per million tokens (input, output), from a 3 November 2026 reference.
PRICES = {TARGET_MODEL: (0.10, 0.50), TUNER_MODEL: (4.00, 20.00)}
# Haiku 5.5 bills a request whose prompt is over this many tokens at a higher rate.
LONG_PROMPT_TOKENS = 100_000
LONG_PROMPT_PRICES = {TARGET_MODEL: (0.50, 2.50)}
CASE_ALLOWANCE = 0.01  # About twice the expected cost. Reserved for each case, and charged if it fails.
EXPECTED_STAGE_COST = {0: 0.10, 1: 3.75, 2: 19.95, 3: 17.10}
TOTAL_LIMIT = 60.00
TARGET_LIMIT, TUNER_LIMIT = 45.00, 15.00
ONE_SHOT_LIMIT, TUNING_RUN_LIMIT = 1.00, 4.50
STAGE3_RESERVE = 25.65
EARLIEST_PAID_DATE = "2026-12-01"
