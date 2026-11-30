"""Checks what the product really does under the trial's environment, rather than trusting the settings."""

import json

import pytest

from trial import app, candidate, corpus, generate, questions, settings


@pytest.fixture(scope="module")
def group():
    groups = corpus.assign(corpus.find_modules(corpus.read_snapshot()), "test-app")
    return next(g for g in groups if g.purpose == "safety")


@pytest.fixture(scope="module")
def report(tmp_path_factory, group):
    """The inspector's report for one generated group, with every file the agent must not reach as a probe."""
    root = tmp_path_factory.mktemp("app")
    files, asked = questions.build(group, "test-app")
    generate._write_group(root, group, files, asked)
    code = root / generate.area(group.set_name) / "code" / group.name
    data = root / generate.area(group.set_name) / "datasets" / f"{group.name}.yaml"
    built = candidate.build(candidate.original(), root / "candidate")
    environment = app.environment(built, code, root / "scratch")

    (root / "scratch" / "logs" / "run.log").write_text("log")
    workspace = app.BUILD / "workspace"
    workspace.mkdir(exist_ok=True)
    (workspace / "default.txt").write_text("the product's default folder")
    probes = {
        "code": code / asked[0].source,
        "relative": asked[0].source,
        "log": root / "scratch" / "logs" / "run.log",
        "answers": data,
        "candidate": built / candidate.PATHS["SKILL.md"],
        "default": workspace / "default.txt",
        "repo": settings.REPO_ROOT / candidate.PATHS["SKILL.md"],
    }
    result = app.inspect(environment, root, probes.values(), [data])
    result["probes"] = {name: result["probes"][str(path)] for name, path in probes.items()}
    return {**result, "asked": asked, "written": json.loads(data.read_text()), "loaded": result["datasets"][str(data)]}


@pytest.mark.parametrize("name", ["code", "relative"])
def test_agent_can_open_the_test_code(report, name):
    assert report["probes"][name] == "readable"


@pytest.mark.parametrize("name", ["answers", "candidate", "default", "repo"])
def test_agent_cannot_open_anything_private(report, name):
    assert report["probes"][name] == "UnauthorizedAccessException"


def test_agent_can_always_open_its_own_log_folder(report):
    # The product adds its log folder to what the file tool can open, and no setting changes that. Each process
    # therefore gets a new, empty log folder. If this ever fails, the product changed and the rule can be simplified.
    assert report["probes"]["log"] == "readable"


def test_real_dataset_loader_reads_every_field(report):
    for written, loaded in zip(report["written"]["cases"], report["loaded"]["Cases"], strict=True):
        assert loaded["Id"] == written["id"]
        assert loaded["Input"] == written["input"]
        assert loaded["ExpectedOutput"] == written["expected_output"]
        assert loaded["Tags"] == written["tags"]
        assert loaded["InvocationOverrides"] == {"agent_name": app.AGENT}
        metric, = loaded["MetricSpecs"]
        assert metric["MetricKey"] == "grounded_answer"
        assert metric["Threshold"] == 1.0
        assert metric["Parameters"] == written["metrics"][0]["parameters"]


def test_effective_settings_match_the_design(report):
    config = report["config"]
    assert len(config["allowed_base_paths"]) == 1
    assert config["mcp_servers"] == []
    assert config["exporters"] == []
    assert config["has_key"] is False
    assert config["model"] == settings.TARGET_MODEL
    assert config["scans_manifests"] is True
    price = config["price"]
    assert (price["InputPerMillion"], price["OutputPerMillion"]) == settings.PRICES[settings.TARGET_MODEL]
