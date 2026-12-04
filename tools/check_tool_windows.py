"""Confirm real native tools own visible windows; stdlib-only OS test tooling.

Window-server evidence is intentionally narrower than application feature QA.
No test flag is injected into upstream apps. Each gets only its normal settings
folder argument, an empty PATH, and the caller's OS network restriction.
"""
import argparse
import ctypes as C
import json
import os
from pathlib import Path
import subprocess
import struct
import zlib
import sys
import time


class WindowUnavailable(ValueError):
    """A verified window was replaced or closed before its pixels were read."""


def windows(pid):
    from ctypes import wintypes as W
    user = C.WinDLL('user32', use_last_error=True)
    callback = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
    user.EnumWindows.argtypes = [callback, W.LPARAM]
    user.GetWindowThreadProcessId.argtypes = [W.HWND, C.POINTER(W.DWORD)]
    user.IsWindowVisible.argtypes = [W.HWND]
    user.GetWindowRect.argtypes = [W.HWND, C.POINTER(W.RECT)]
    user.GetWindowTextW.argtypes = [W.HWND, W.LPWSTR, C.c_int]
    found = []
    @callback
    def visit(window, _):
        owner = W.DWORD()
        user.GetWindowThreadProcessId(window, C.byref(owner))
        if owner.value == pid and user.IsWindowVisible(window):
            bounds, title = W.RECT(), C.create_unicode_buffer(1024)
            if user.GetWindowRect(window, C.byref(bounds)):
                user.GetWindowTextW(window, title, len(title))
                found.append({'id': int(window), 'title': title.value,
                              'width': bounds.right - bounds.left, 'height': bounds.bottom - bounds.top})
        return True
    if not user.EnumWindows(visit, 0):
        raise C.WinError(C.get_last_error())
    return found


def macos(pid):
    cf = C.CDLL('/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation')
    cg = C.CDLL('/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics')
    cf.CFStringCreateWithCString.argtypes = [C.c_void_p, C.c_char_p, C.c_uint32]
    cf.CFStringCreateWithCString.restype = C.c_void_p
    cf.CFDictionaryGetValue.argtypes = [C.c_void_p, C.c_void_p]
    cf.CFDictionaryGetValue.restype = C.c_void_p
    cf.CFArrayGetCount.argtypes = [C.c_void_p]
    cf.CFArrayGetCount.restype = C.c_long
    cf.CFArrayGetValueAtIndex.argtypes = [C.c_void_p, C.c_long]
    cf.CFArrayGetValueAtIndex.restype = C.c_void_p
    cf.CFNumberGetValue.argtypes = [C.c_void_p, C.c_int, C.c_void_p]
    cf.CFNumberGetValue.restype = C.c_bool
    cf.CFStringGetCString.argtypes = [C.c_void_p, C.c_char_p, C.c_long, C.c_uint32]
    cf.CFStringGetCString.restype = C.c_bool
    cf.CFRelease.argtypes = [C.c_void_p]
    cg.CGWindowListCopyWindowInfo.argtypes = [C.c_uint32, C.c_uint32]
    cg.CGWindowListCopyWindowInfo.restype = C.c_void_p
    def value(dictionary, name):
        key = cf.CFStringCreateWithCString(None, name.encode(), 0x08000100)
        try:
            return cf.CFDictionaryGetValue(dictionary, key)
        finally:
            cf.CFRelease(key)
    def number(dictionary, name):
        v, result = value(dictionary, name), C.c_longlong()
        if not v or not cf.CFNumberGetValue(v, 4, C.byref(result)):
            return None
        return result.value
    # On-screen windows only, excluding desktop elements. Titles may be redacted
    # without screen-recording permission; owner PID and bounds remain evidence.
    listing = cg.CGWindowListCopyWindowInfo(1 | 16, 0)
    if not listing:
        raise ValueError('No connection to the macOS window server')
    found = []
    try:
        for index in range(cf.CFArrayGetCount(listing)):
            item = cf.CFArrayGetValueAtIndex(listing, index)
            if number(item, 'kCGWindowOwnerPID') != pid or number(item, 'kCGWindowLayer') != 0:
                continue
            bounds = value(item, 'kCGWindowBounds')
            if not bounds:
                continue
            title, buffer = value(item, 'kCGWindowName'), C.create_string_buffer(4096)
            text = buffer.value.decode('utf-8', errors='replace') if title and cf.CFStringGetCString(title, buffer, len(buffer), 0x08000100) else None
            found.append({'id': number(item, 'kCGWindowNumber'), 'title': text,
                          'width': number(bounds, 'Width'), 'height': number(bounds, 'Height')})
        return found
    finally:
        cf.CFRelease(listing)


class XAttributes(C.Structure):
    _fields_ = [('x', C.c_int), ('y', C.c_int), ('width', C.c_int), ('height', C.c_int),
                ('border_width', C.c_int), ('depth', C.c_int), ('visual', C.c_void_p),
                ('root', C.c_ulong), ('window_class', C.c_int), ('bit_gravity', C.c_int),
                ('win_gravity', C.c_int), ('backing_store', C.c_int), ('backing_planes', C.c_ulong),
                ('backing_pixel', C.c_ulong), ('save_under', C.c_int), ('colormap', C.c_ulong),
                ('map_installed', C.c_int), ('map_state', C.c_int), ('all_event_masks', C.c_long),
                ('your_event_mask', C.c_long), ('do_not_propagate_mask', C.c_long),
                ('override_redirect', C.c_int), ('screen', C.c_void_p)]


class XClassHint(C.Structure):
    _fields_ = [('res_name', C.c_void_p), ('res_class', C.c_void_p)]


class XError(C.Structure):
    _fields_ = [('type', C.c_int), ('display', C.c_void_p), ('resource', C.c_ulong),
                ('serial', C.c_ulong), ('code', C.c_ubyte), ('request', C.c_ubyte), ('minor', C.c_ubyte)]


def linux(pid):
    x = C.CDLL('libX11.so.6')
    x.XOpenDisplay.argtypes = [C.c_char_p]
    x.XOpenDisplay.restype = C.c_void_p
    x.XDefaultRootWindow.argtypes = [C.c_void_p]
    x.XDefaultRootWindow.restype = C.c_ulong
    x.XInternAtom.argtypes = [C.c_void_p, C.c_char_p, C.c_int]
    x.XInternAtom.restype = C.c_ulong
    x.XQueryTree.argtypes = [C.c_void_p, C.c_ulong, C.POINTER(C.c_ulong), C.POINTER(C.c_ulong), C.POINTER(C.POINTER(C.c_ulong)), C.POINTER(C.c_uint)]
    x.XGetWindowProperty.argtypes = [C.c_void_p, C.c_ulong, C.c_ulong, C.c_long, C.c_long, C.c_int, C.c_ulong,
                                    C.POINTER(C.c_ulong), C.POINTER(C.c_int), C.POINTER(C.c_ulong), C.POINTER(C.c_ulong), C.POINTER(C.c_void_p)]
    x.XGetWindowAttributes.argtypes = [C.c_void_p, C.c_ulong, C.POINTER(XAttributes)]
    x.XFetchName.argtypes = [C.c_void_p, C.c_ulong, C.POINTER(C.c_void_p)]
    x.XGetClassHint.argtypes = [C.c_void_p, C.c_ulong, C.POINTER(XClassHint)]
    x.XFree.argtypes = [C.c_void_p]
    x.XCloseDisplay.argtypes = [C.c_void_p]
    x.XSetErrorHandler.argtypes = [C.c_void_p]
    x.XSetErrorHandler.restype = C.c_void_p
    errors = []
    @C.CFUNCTYPE(C.c_int, C.c_void_p, C.POINTER(XError))
    def on_error(_, event):
        errors.append(event.contents.code)
        return 0
    display = x.XOpenDisplay(None)
    if not display:
        raise ValueError('X11 startup acceptance requires a running display')
    previous = x.XSetErrorHandler(C.cast(on_error, C.c_void_p))
    found = []
    try:
        atom = x.XInternAtom(display, b'_NET_WM_PID', 0)
        title_atom = x.XInternAtom(display, b'_NET_WM_NAME', 0)
        utf8_atom = x.XInternAtom(display, b'UTF8_STRING', 0)
        pending = [x.XDefaultRootWindow(display)]
        visited = set()
        while pending:
            window = pending.pop()
            if window in visited:
                continue
            visited.add(window)
            root, parent, count, children = C.c_ulong(), C.c_ulong(), C.c_uint(), C.POINTER(C.c_ulong)()
            if x.XQueryTree(display, window, C.byref(root), C.byref(parent), C.byref(children), C.byref(count)):
                pending.extend(children[i] for i in range(count.value))
                if children:
                    x.XFree(children)
            actual, format_, length, remaining, data = C.c_ulong(), C.c_int(), C.c_ulong(), C.c_ulong(), C.c_void_p()
            status = x.XGetWindowProperty(display, window, atom, 0, 1, 0, 6, C.byref(actual), C.byref(format_), C.byref(length), C.byref(remaining), C.byref(data))
            try:
                if status or actual.value != 6 or format_.value != 32 or length.value != 1 or not data:
                    continue
                if C.cast(data, C.POINTER(C.c_ulong))[0] != pid:
                    continue
                attrs = XAttributes()
                if not x.XGetWindowAttributes(display, window, C.byref(attrs)) or attrs.map_state != 2:
                    continue
                # Modern Electron windows may publish only the EWMH UTF-8
                # title, without the older WM_NAME read by XFetchName.
                title_type, title_format, title_length, title_remaining = C.c_ulong(), C.c_int(), C.c_ulong(), C.c_ulong()
                name = C.c_void_p()
                title_status = x.XGetWindowProperty(display, window, title_atom, 0, 1024, 0, utf8_atom,
                    C.byref(title_type), C.byref(title_format), C.byref(title_length), C.byref(title_remaining), C.byref(name))
                try:
                    title = (C.string_at(name, title_length.value).decode('utf-8', errors='replace')
                             if not title_status and title_type.value == utf8_atom and title_format.value == 8 and name else None)
                finally:
                    if name:
                        x.XFree(name)
                if title is None:
                    name = C.c_void_p()
                    x.XFetchName(display, window, C.byref(name))
                    title = C.string_at(name).decode('utf-8', errors='replace') if name else None
                    if name:
                        x.XFree(name)
                hint = XClassHint()
                window_class = None
                if x.XGetClassHint(display, window, C.byref(hint)):
                    try:
                        window_class = C.string_at(hint.res_class).decode('utf-8', errors='replace') if hint.res_class else None
                    finally:
                        if hint.res_name: x.XFree(hint.res_name)
                        if hint.res_class: x.XFree(hint.res_class)
                found.append({'id': window, 'title': title, 'width': attrs.width, 'height': attrs.height,
                              'window_class': window_class})
            finally:
                if data:
                    x.XFree(data)
        # Windows may disappear between tree enumeration and attribute reads.
        # Tolerate only BadWindow; all other protocol errors fail the probe.
        if any(code != 3 for code in errors):
            raise ValueError(f'X11 window probe failed: {errors}')
        return found
    finally:
        x.XCloseDisplay(display)
        x.XSetErrorHandler(previous)


class XImage(C.Structure):
    # Prefix of Xlib's XImage, through its color masks. Xlib owns the object.
    _fields_ = [('width', C.c_int), ('height', C.c_int), ('xoffset', C.c_int), ('format', C.c_int),
                ('data', C.c_void_p), ('byte_order', C.c_int), ('bitmap_unit', C.c_int),
                ('bitmap_bit_order', C.c_int), ('bitmap_pad', C.c_int), ('depth', C.c_int),
                ('bytes_per_line', C.c_int), ('bits_per_pixel', C.c_int), ('red_mask', C.c_ulong),
                ('green_mask', C.c_ulong), ('blue_mask', C.c_ulong)]


def linux_screenshot(window, destination):
    x = C.CDLL('libX11.so.6')
    x.XOpenDisplay.argtypes, x.XOpenDisplay.restype = [C.c_char_p], C.c_void_p
    x.XGetImage.argtypes = [C.c_void_p, C.c_ulong, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_ulong, C.c_int]
    x.XGetImage.restype = C.POINTER(XImage)
    x.XDestroyImage.argtypes = [C.POINTER(XImage)]
    x.XCloseDisplay.argtypes = [C.c_void_p]
    x.XSync.argtypes = [C.c_void_p, C.c_int]
    x.XSetErrorHandler.argtypes, x.XSetErrorHandler.restype = [C.c_void_p], C.c_void_p
    errors = []
    @C.CFUNCTYPE(C.c_int, C.c_void_p, C.POINTER(XError))
    def on_error(_, event):
        errors.append(event.contents.code)
        return 0
    display = x.XOpenDisplay(None)
    if not display:
        raise ValueError('Cannot capture the verified X11 window')
    previous = x.XSetErrorHandler(C.cast(on_error, C.c_void_p))
    captured = None
    try:
        captured = x.XGetImage(display, window['id'], 0, 0, window['width'], window['height'], C.c_ulong(-1).value, 2)
        x.XSync(display, 0)
        if errors:
            if all(code in (3, 9) for code in errors):
                raise WindowUnavailable('X11 window disappeared before capture')
            raise ValueError('X11 screenshot failed: ' + str(errors))
        if not captured:
            raise WindowUnavailable('X11 returned no window pixels')
        info = captured.contents
        if info.bits_per_pixel not in (16, 24, 32) or not all((info.red_mask, info.green_mask, info.blue_mask)):
            raise ValueError('Unsupported X11 screenshot pixel format')
        pixels = C.string_at(info.data, info.bytes_per_line * info.height)
        rows, size = bytearray(), info.bits_per_pixel // 8
        order = 'little' if info.byte_order == 0 else 'big'
        for y in range(info.height):
            rows.append(0)  # PNG unfiltered RGB scanline.
            for px in range(info.width):
                offset = y * info.bytes_per_line + px * size
                pixel = int.from_bytes(pixels[offset:offset + size], order)
                rows.extend((pixel & mask) * 255 // mask for mask in (info.red_mask, info.green_mask, info.blue_mask))
        def chunk(kind, data):
            return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
        png = b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', info.width, info.height, 8, 2, 0, 0, 0))
        Path(destination).write_bytes(png + chunk(b'IDAT', zlib.compress(rows)) + chunk(b'IEND', b''))
    finally:
        if captured:
            x.XDestroyImage(captured)
        x.XCloseDisplay(display)
        x.XSetErrorHandler(previous)


def check(executable, work, *, title_hint=None, settings_flag=None, timeout=30, stable_seconds=3):
    executable, work = Path(executable).resolve(), Path(work).resolve()
    work.mkdir(parents=True)
    settings = work / 'settings'
    settings.mkdir()
    env = {k: v for k, v in os.environ.items() if not k.startswith(('JAVA_', 'JDK_', 'PYTHON', 'VIRTUAL_ENV', 'LD_', 'DYLD_'))}
    env.update(PATH=str(work / 'no-external-runtimes'), HOME=str(work), USERPROFILE=str(work))
    for variable in ('APPDATA', 'LOCALAPPDATA', 'XDG_CONFIG_HOME', 'XDG_CACHE_HOME'):
        directory = work / variable.lower()
        directory.mkdir()
        env[variable] = str(directory)
    if sys.platform == 'linux':
        env.pop('WAYLAND_DISPLAY', None)
        env['SDL_VIDEODRIVER'] = 'x11'
    probe = windows if os.name == 'nt' else macos if sys.platform == 'darwin' else linux
    start, visible_since, evidence = time.monotonic(), None, None
    arguments = [str(executable), *([settings_flag] if settings_flag else []), str(settings)]
    with (work / 'stdout.log').open('wb') as out, (work / 'stderr.log').open('wb') as err:
        process = subprocess.Popen(arguments, cwd=work, env=env, stdout=out, stderr=err)
        try:
            while time.monotonic() - start < timeout:
                if process.poll() is not None:
                    raise ValueError(f'Tool exited before stable native window: {process.returncode}; see {work}')
                candidates = [w for w in probe(process.pid) if w['width'] and w['width'] >= 200 and w['height'] and w['height'] >= 150]
                if title_hint:
                    candidates = [w for w in candidates if (not w['title'] and sys.platform == 'darwin')
                                  or w['title'] and title_hint.casefold() in w['title'].casefold()]
                if candidates:
                    if visible_since is None:
                        visible_since = time.monotonic()
                    evidence = candidates
                    if time.monotonic() - visible_since >= stable_seconds:
                        if sys.platform == 'linux':
                            try:
                                linux_screenshot(evidence[0], work / 'window.png')
                            except WindowUnavailable:
                                visible_since = None
                                continue
                        return {'executable': str(executable), 'arguments': arguments[1:], 'pid': process.pid, 'windows': evidence,
                                'startup_ms': round((visible_since - start) * 1000), 'stable_seconds': stable_seconds}
                else:
                    visible_since = None
                time.sleep(0.1)
            raise ValueError(f'No stable visible native window within {timeout}s: {executable}; see {work}')
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=10)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--lock', type=Path, required=True)
    p.add_argument('--release', required=True)
    p.add_argument('--target', required=True)
    p.add_argument('--root', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    a = p.parse_args()
    definition = json.loads(a.lock.read_text())['releases'][a.release]['targets'][a.target]
    reports = []
    for package in definition['packages']:
        print('Opening ' + package['id'], flush=True)
        titles = {'glass': 'Glass', 'outlineviewer': 'OutlineViewer', 'sysid': 'System Identification',
                  'datalogtool': 'Datalog Tool', 'wpical': 'WPIcal'}
        evidence = check(a.root / package['executable'], a.output / package['id'],
                         title_hint=titles[package['id'].removeprefix('org.wpilib.')],
                         settings_flag='--save-dir' if package['id'] == 'org.wpilib.datalogtool' else None)
        reports.append({'component': package['id'], 'version': package['version'], **evidence})
        print('Visible window verified: ' + package['id'], flush=True)
    a.output.mkdir(parents=True, exist_ok=True)
    (a.output / 'windows.json').write_text(json.dumps({'target': a.target, 'checks': reports}, indent=2) + '\n')


if __name__ == '__main__':
    main()
