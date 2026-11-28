"""Inspect direct and delay-loaded PE imports without running Windows binaries."""
from pathlib import Path
import struct

from .dashboard_packages import binary_architectures

# ComBase is an OS component since Windows 8 (Microsoft RoRegisterActivationFactories requirements).
WINDOWS_SYSTEM = set(('kernel32 user32 gdi32 gdi32full shell32 advapi32 ole32 oleaut32 combase ws2_32 '
    'iphlpapi userenv ntdll bcrypt bcryptprimitives crypt32 cryptbase cryptnet wintrust dwmapi '
    'shlwapi shcore comdlg32 comctl32 uxtheme winmm version netapi32 secur32 imm32 setupapi '
    'cfgmgr32 powrprof psapi dnsapi msvcrt ucrtbase rpcrt4 ntasn1 ncrypt d3d11 d3d12 dxgi '
    'd3dcompiler_47 dxcore opengl32 glu32 wsock32 cabinet normaliz ntmarta imagehlp dbghelp '
    'dbgcore winhttp wininet urlmon wtsapi32 hid usp10 msimg32 dwrite d2d1 propsys avrt authz d3d9 mpr uiautomationcore').split())
# FontSub is an inbox Windows GDI component used by Skia.
WINDOWS_SYSTEM.add('fontsub')
WINDOWS_SYSTEM = {n + '.dll' for n in WINDOWS_SYSTEM} | {'winspool.drv'}


def pe_imports(path):
    data = Path(path).read_bytes()
    def u32(at): return struct.unpack_from('<I', data, at)[0]
    def u16(at): return struct.unpack_from('<H', data, at)[0]
    pe = u32(0x3c)
    if data[pe:pe+4] != b'PE\0\0': raise ValueError('Not a PE executable')
    optional, count = pe + 24, u16(pe + 6)
    pe64 = u16(optional) == 0x20b
    directories = optional + (112 if pe64 else 96)
    image_base = struct.unpack_from('<Q' if pe64 else '<I', data, optional + (24 if pe64 else 28))[0]
    sections = optional + u16(pe + 20)
    def offset(rva):
        for i in range(count):
            at = sections + 40*i
            virtual, address, raw_size, raw = struct.unpack_from('<IIII', data, at + 8)
            if address <= rva < address + max(virtual, raw_size): return raw + rva - address
        raise ValueError(f'Unmapped PE RVA {rva}')
    names = set()
    for index, stride, name_at in [(1,20,12),(13,32,4)]:
        rva = u32(directories + index*8)
        if not rva: continue
        at = offset(rva)
        while any(data[at:at+stride]):
            name_rva = u32(at+name_at)
            if index == 13 and not u32(at) & 1: name_rva -= image_base
            start = offset(name_rva)
            end = data.index(b'\0', start, start+256)
            names.add(data[start:end].decode('ascii').lower())
            at += stride
    return sorted(names)


def verify_private_runtime(executable):
    """Require every non-inbox import beside the executable, recursively.

    Media Foundation is an inbox desktop component (Windows N needs the Media
    Feature Pack). This is a tool requirement, not a manager dependency.
    """
    executable = Path(executable)
    architecture = binary_architectures(executable)
    if architecture[0] != "windows":
        raise ValueError("Private Windows runtime verification requires a PE executable")
    local = {p.name.lower(): p for p in executable.parent.iterdir() if p.is_file()}
    system = WINDOWS_SYSTEM | {"mf.dll", "mfplat.dll", "mfreadwrite.dll", "mfuuid.dll"}
    pending, checked = [executable], {}
    while pending:
        path = pending.pop()
        if path.name.lower() in checked:
            continue
        if binary_architectures(path) != architecture:
            raise ValueError(f"Private Windows runtime architecture differs: {path.name}")
        imports = pe_imports(path)
        checked[path.name.lower()] = imports
        for name in imports:
            if name in system or name.startswith(("api-ms-win-", "ext-ms-win-")):
                continue
            dependency = local.get(name)
            if dependency is None or dependency.is_symlink():
                raise ValueError(f"Missing private Windows runtime {name} required by {path.name}")
            pending.append(dependency)
    return checked
