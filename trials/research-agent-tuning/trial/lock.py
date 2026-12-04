"""Makes the test code read-only for this account, using Windows permissions.

An administrator's process can hold privileges that bypass these rules. Git Bash turns them on, so without
``drop_privileges`` a locked folder could still gain folders and lose files.
"""

import ctypes
import os
import subprocess
import uuid
from ctypes import wintypes
from pathlib import Path

from . import app

_BYPASS = ("SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege")
_REMOVED = 0x4
_ADJUST_AND_QUERY = 0x28


class _Privileges(ctypes.Structure):
    """One privilege, laid out as Windows' TOKEN_PRIVILEGES."""

    _pack_ = 4
    _fields_ = [("count", wintypes.DWORD), ("luid", ctypes.c_int64), ("attributes", wintypes.DWORD)]


def drop_privileges() -> None:
    """Permanently removes the bypass privileges from this process, so programs it starts cannot inherit them."""
    kernel, security = (ctypes.WinDLL(name, use_last_error=True) for name in ("kernel32", "advapi32"))
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    security.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
    security.AdjustTokenPrivileges.argtypes = [
        wintypes.HANDLE, wintypes.BOOL, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p, ctypes.c_void_p]

    token = wintypes.HANDLE()
    if not security.OpenProcessToken(kernel.GetCurrentProcess(), _ADJUST_AND_QUERY, ctypes.byref(token)):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        for name in _BYPASS:
            luid = ctypes.c_int64()
            if not security.LookupPrivilegeValueW(None, name, ctypes.byref(luid)):
                raise ctypes.WinError(ctypes.get_last_error())
            change = _Privileges(1, luid.value, _REMOVED)
            # Succeeds even when this account never had the privilege.
            if not security.AdjustTokenPrivileges(token, False, ctypes.byref(change), 0, None, None):
                raise ctypes.WinError(ctypes.get_last_error())
    finally:
        kernel.CloseHandle(token)


def set_write_lock(folder: Path, locked: bool) -> None:
    """Adds or removes the rule that stops this account adding, changing or deleting anything in ``folder``."""
    account = "\\".join((os.environ["USERDOMAIN"], os.environ["USERNAME"]))
    # Separate rights, because denying the combined write right (W) also stops files being read.
    rule = ["/deny", f"{account}:(OI)(CI)(WD,AD,WEA,WA,DE,DC)"] if locked else ["/remove:d", account]
    subprocess.run(["icacls", str(folder), *rule], capture_output=True, check=True, creationflags=app.NO_WINDOW)


def require_write_lock(folder: Path) -> None:
    """Tries to add a file and a folder, and raises if either works."""
    probe = folder / f"lock-test-{uuid.uuid4().hex}"
    for create, remove in ((probe.touch, probe.unlink), (probe.mkdir, probe.rmdir)):
        try:
            create()
        except PermissionError:
            continue
        remove()
        raise RuntimeError(f"{folder} can be changed. Nothing runs until it is locked.")
