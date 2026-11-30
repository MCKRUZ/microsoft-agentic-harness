"""Checks this computer can spare the resources before each piece of work."""

import ctypes
import shutil
import socket
from pathlib import Path

from . import settings
from .ledger import Stop

COMFYUI_PORT = 8188
_GB = 1024 ** 3


class _Memory(ctypes.Structure):
    """Windows' MEMORYSTATUSEX."""

    _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong), *(
        (name, ctypes.c_ulonglong) for name in (
            "total", "available", "page_total", "page_available", "virtual_total", "virtual_available", "extended"))]


def free_ram_gb() -> float:
    """Free memory in GB."""
    memory = _Memory(length=ctypes.sizeof(_Memory))
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory)):
        raise ctypes.WinError()
    return memory.available / _GB


def comfyui_running() -> bool:
    """True if anything answers on ComfyUI's port."""
    with socket.socket() as connection:
        connection.settimeout(1)
        return connection.connect_ex(("127.0.0.1", COMFYUI_PORT)) == 0


def check(folder: Path) -> None:
    """Raises ``Stop`` if memory or disk space is low, or ComfyUI is running."""
    if (ram := free_ram_gb()) < settings.MIN_FREE_RAM_GB:
        raise Stop(f"Only {ram:.1f} GB of memory is free; {settings.MIN_FREE_RAM_GB} GB is needed.")
    if (disk := shutil.disk_usage(folder).free / _GB) < settings.MIN_FREE_DISK_GB:
        raise Stop(f"Only {disk:.1f} GB of disk space is free; {settings.MIN_FREE_DISK_GB} GB is needed.")
    if comfyui_running():
        raise Stop("ComfyUI is running. Stop it first.")
