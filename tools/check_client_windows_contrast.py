"""Test live Windows contrast settings on an explicitly disposable desktop.

Uses SPI_GETHIGHCONTRAST/SPI_SETHIGHCONTRAST, never registry edits. The original
flags and effective system colors are restored in finally. A previously unset
default scheme can be initialized by Windows; the report records that change. CI must opt in to desktop changes.
https://learn.microsoft.com/windows/win32/api/winuser/ns-winuser-highcontrastw
"""
import argparse
import ctypes
from ctypes import wintypes
import hashlib
import faulthandler
import json
import os
from pathlib import Path
import subprocess
import time


def check(args):
    faulthandler.enable()
    class HighContrast(ctypes.Structure):
        _fields_ = [('size', wintypes.UINT), ('flags', wintypes.DWORD), ('scheme', ctypes.c_void_p)]

    user32 = ctypes.WinDLL('user32', use_last_error=True)
    user32.SystemParametersInfoW.argtypes = [wintypes.UINT, wintypes.UINT, ctypes.c_void_p, wintypes.UINT]
    user32.SystemParametersInfoW.restype = wintypes.BOOL
    user32.GetSysColor.argtypes = [ctypes.c_int]
    user32.GetSysColor.restype = wintypes.DWORD

    def colors():
        return {str(index): user32.GetSysColor(index) for index in (5, 8, 13, 14, 17)}

    def read():
        print('Reading Windows high-contrast settings', flush=True)
        value = HighContrast(size=ctypes.sizeof(HighContrast))
        if not user32.SystemParametersInfoW(0x0042, value.size, ctypes.byref(value), 0):
            raise ctypes.WinError(ctypes.get_last_error())
        # Keep the small native scheme buffer for this short-lived process.
        # LocalFree after a repeated GET following SET caused heap corruption
        # (0xc0000374) on Windows Server 2022, despite the API documentation.
        # Copy the string immediately; never retain or mutate the native pointer.
        return value.flags, ctypes.wstring_at(value.scheme) if value.scheme else None

    scheme_buffers = []

    def apply(flags, scheme):
        print(f'Applying Windows contrast flags={flags:#x}, scheme={scheme!r}', flush=True)
        text = ctypes.create_unicode_buffer(scheme) if scheme is not None else None
        # Preserve setter input buffers through every transition as well.
        if text is not None:
            scheme_buffers.append(text)
        value = HighContrast(ctypes.sizeof(HighContrast), flags,
                             ctypes.cast(text, ctypes.c_void_p).value if text is not None else None)
        # Persist the temporary selection in this disposable user profile and
        # notify existing windows. The Windows theme service otherwise reapplies
        # the previously saved scheme instead of the requested light palette.
        # The same API restores the original effective settings in finally.
        if not user32.SystemParametersInfoW(0x0043, value.size, ctypes.byref(value), 3):
            raise ctypes.WinError(ctypes.get_last_error())
        print('Applied Windows contrast settings', flush=True)

    app = args.app.resolve() if args.app else None
    work, report = args.work.resolve(), args.report.resolve()
    work.mkdir(parents=True, exist_ok=False)
    report.parent.mkdir(parents=True, exist_ok=True)
    original_flags, original_scheme = read()
    original_colors = colors()
    if original_flags & 1:
        raise RuntimeError('Use a disposable desktop that starts in normal contrast mode')
    app_hash = None
    if app is not None:
        with app.open('rb') as stream:
            app_hash = hashlib.file_digest(stream, 'sha256').hexdigest()
    result = {'schema': 1, 'application_sha256': app_hash, 'checks': [], 'effective_settings_restored': False,
              'original_scheme': original_scheme, 'original_colors': original_colors}
    process = None
    ui = work / 'ui.json'
    normal_flags = original_flags & ~0x1001

    def wait_colors(expected, description):
        # SPI returns before the theme service finishes updating system colors.
        # Confirm a stable palette before issuing another transition or checking
        # restoration; back-to-back toggles can otherwise overwrite each other.
        deadline = time.monotonic() + 25
        stable_since = None
        while time.monotonic() < deadline:
            current = colors()
            if all(current[key] == value for key, value in expected.items()):
                stable_since = stable_since or time.monotonic()
                if time.monotonic() - stable_since >= 0.3:
                    print(f'{description}: {current}', flush=True)
                    return
            else:
                stable_since = None
            time.sleep(0.1)
        raise AssertionError(f'Timed out waiting for {description}: {colors()}')

    def normal():
        apply(normal_flags, original_scheme)
        wait_colors(original_colors, 'normal system palette')

    def activate_scheme(scheme, dark):
        normal()
        apply(normal_flags | 1, scheme)
        wait_colors({'5': 0 if dark else 0xffffff, '8': 0xffffff if dark else 0}, scheme)
        flags, actual_scheme = read()
        assert flags & 1 and actual_scheme == scheme, (flags, actual_scheme)


    def wait_file(path):
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            if path.is_file():
                return json.loads(path.read_text())
            if process.poll() is not None:
                raise AssertionError(f'Application exited before {path.name}: {process.returncode}')
            time.sleep(0.1)
        raise AssertionError('Timed out waiting for ' + path.name)

    try:
        # HCF_OPTION_NOTHEMECHANGE must be clear while toggling contrast mode.
        normal()
        if args.settings_only:
            for scheme, dark in [('High Contrast Black', True), ('High Contrast White', False)]:
                activate_scheme(scheme, dark)
                result['checks'].append(scheme)
            normal()
            result['checks'].append('normal-system-palette')
            result['status'] = 'passed'
            print('Windows settings preflight passed', flush=True)
            return
        env = {key: value for key, value in os.environ.items() if not key.startswith(('WPILIB_', 'PYTHON'))}
        with (work / 'application.log').open('w') as log:
            process = subprocess.Popen([str(app), '--root', str(work / 'installation'),
                                        '--ui-test-report', str(ui), '--ui-test-command', 'contrast-changes'],
                                       env=env, stdout=log, stderr=log)
            wait_file(ui.with_suffix('.startup.json'))
            for scheme, phase, expected, background, foreground in [
                ('High Contrast Black', 'contrast-dark', 'high-contrast-dark', ('black', '#ff000000'), ('white', '#ffffffff')),
                ('High Contrast White', 'contrast-light', 'high-contrast-light', ('white', '#ffffffff'), ('black', '#ff000000')),
            ]:
                activate_scheme(scheme, phase == 'contrast-dark')
                frame = wait_file(ui.with_suffix('.' + phase + '.json'))
                assert frame['ui_contrast'] == expected and frame['native_window'], frame
                assert frame['ui_background'].lower() in background, frame
                assert frame['ui_foreground'].lower() in foreground, frame
                assert Path(frame['screenshot']).is_file(), frame
                result['checks'].append(phase)
            normal()
            frame = wait_file(ui.with_suffix('.contrast-normal.json'))
            assert frame['ui_contrast'] == 'normal', frame
            assert process.wait(timeout=30) == 0
            final = json.loads(ui.read_text())
            assert final['error'] is None and final['ui_contrast'] == 'normal', final
            assert not (work / 'installation').exists()
            result['checks'].append('normal-theme-restored-without-restart')
        result['status'] = 'passed'
    except Exception as error:
        result['status'] = 'failed'
        result['error'] = str(error)
        raise
    finally:
        try:
            if process is not None and process.poll() is None:
                subprocess.run(['taskkill', '/PID', str(process.pid), '/T', '/F'],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=20)
                process.wait(timeout=10)
        finally:
            try:
                apply(original_flags, original_scheme)
                wait_colors(original_colors, 'restored system palette')
                restored = read()
                restored_colors = colors()
                result['restored_scheme'] = restored[1]
                result['restored_colors'] = restored_colors
                # An empty original scheme means Windows has not initialized
                # its default contrast choice. SPI cannot clear it afterward.
                # Require exact restoration when a choice existed, and always
                # verify the flags and effective palette on this disposable CI
                # desktop. Record the initialized name rather than hiding it.
                assert restored[0] == original_flags, restored
                assert not original_scheme or restored[1] == original_scheme, restored
                assert restored_colors == original_colors, restored_colors
                result['default_scheme_initialized'] = not original_scheme and bool(restored[1])
                result['effective_settings_restored'] = True
                result['default_scheme_restored'] = restored[1] == original_scheme
            except Exception as error:
                result['status'] = 'failed'
                result['restoration_error'] = str(error)
                raise
            finally:
                report.write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path)
    parser.add_argument('--settings-only', action='store_true', help='Check Windows transitions before building an application')
    for name in ('work', 'report'):
        parser.add_argument('--' + name, required=True, type=Path)
    parser.add_argument('--allow-desktop-settings', action='store_true',
                        help='Explicitly allow temporary contrast changes on this disposable desktop')
    args = parser.parse_args()
    if os.name != 'nt' or not args.allow_desktop_settings:
        parser.error('Requires Windows and explicit --allow-desktop-settings on a disposable desktop')
    if not args.settings_only and args.app is None:
        parser.error('--app is required unless --settings-only is selected')
    check(args)
