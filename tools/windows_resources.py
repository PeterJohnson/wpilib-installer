"""Non-sensitive resource observations from disposable Windows acceptance hosts."""
import os
from pathlib import Path
import shutil


def snapshot(*paths):
    if os.name != 'nt':
        return {}
    import ctypes as C
    # https://learn.microsoft.com/windows/win32/api/sysinfoapi/ns-sysinfoapi-memorystatusex
    class Memory(C.Structure):
        _fields_ = [('length', C.c_uint32), ('load', C.c_uint32),
                    *[(name, C.c_uint64) for name in ('total_physical', 'available_physical',
                        'commit_limit', 'available_commit', 'total_virtual', 'available_virtual', 'reserved')]]
    memory = Memory(); memory.length = C.sizeof(memory)
    kernel = C.WinDLL('kernel32', use_last_error=True)
    kernel.GlobalMemoryStatusEx.argtypes = [C.POINTER(Memory)]
    kernel.GlobalMemoryStatusEx.restype = C.c_int
    if not kernel.GlobalMemoryStatusEx(C.byref(memory)):
        raise C.WinError(C.get_last_error())
    volumes = sorted({Path(path).resolve().anchor for path in paths})
    return {'memory_load_percent': memory.load, 'physical_bytes': memory.total_physical,
            'available_physical_bytes': memory.available_physical, 'available_commit_bytes': memory.available_commit,
            'volumes': {volume: shutil.disk_usage(volume)._asdict() for volume in volumes}}
