"""Question material shared by the generator and spot-check tests. It is built once, from test seeds only."""

import pytest

from trial import corpus, questions


@pytest.fixture(scope="session")
def modules():
    return corpus.find_modules(corpus.read_snapshot())


@pytest.fixture(scope="session")
def groups(modules):
    return corpus.assign(modules, "test-open")


@pytest.fixture(scope="session")
def built(groups):
    return [(g, *questions.build(g, "test-sealed" if g.set_name == "sealed" else "test-open")) for g in groups]


@pytest.fixture(scope="session")
def asked(built):
    return [(group, items) for group, _, items in built]
