"""The research agent must not be able to change the code it is tested on, whichever shell starts the trial."""

import pytest

from trial import lock


@pytest.fixture
def locked(tmp_path):
    lock.drop_privileges()
    folder = tmp_path / "code"
    (folder / "src").mkdir(parents=True)
    (folder / "src" / "A.cs").write_text("original")
    lock.set_write_lock(folder, True)
    yield folder
    lock.set_write_lock(folder, False)
    (folder / "src" / "A.cs").write_text("unlocked")


def test_locked_code_can_be_read_and_listed(locked):
    assert (locked / "src" / "A.cs").read_text() == "original"
    assert [path.name for path in (locked / "src").iterdir()] == ["A.cs"]


@pytest.mark.parametrize("attempt", [
    lambda folder: (folder / "src" / "A.cs").write_text("changed"),
    lambda folder: (folder / "src" / "B.cs").write_text("new"),
    lambda folder: (folder / "new").mkdir(),
    lambda folder: (folder / "src" / "A.cs").unlink(),
    lambda folder: (folder / "src" / "A.cs").rename(folder / "src" / "C.cs"),
], ids=["overwrite", "new file", "new folder", "delete", "rename"])
def test_locked_code_cannot_be_changed(locked, attempt):
    with pytest.raises(PermissionError):
        attempt(locked)
    assert (locked / "src" / "A.cs").read_text() == "original"


def test_lock_check_passes_when_locked(locked):
    lock.require_write_lock(locked)


def test_lock_check_fails_when_unlocked_and_leaves_nothing_behind(tmp_path):
    with pytest.raises(RuntimeError, match="can be changed"):
        lock.require_write_lock(tmp_path)
    assert list(tmp_path.iterdir()) == []
