"""X11 capture must survive startup-window replacement without hiding failures."""
import ctypes as C
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


def probe(directory):
    from tools.check_tool_windows import linux_screenshot, WindowUnavailable
    x = C.CDLL('libX11.so.6')
    x.XOpenDisplay.argtypes, x.XOpenDisplay.restype = [C.c_char_p], C.c_void_p
    x.XDefaultRootWindow.argtypes, x.XDefaultRootWindow.restype = [C.c_void_p], C.c_ulong
    x.XCreateSimpleWindow.argtypes = [C.c_void_p, C.c_ulong, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_uint, C.c_ulong, C.c_ulong]
    x.XCreateSimpleWindow.restype = C.c_ulong
    x.XMapWindow.argtypes = [C.c_void_p, C.c_ulong]
    x.XDestroyWindow.argtypes = [C.c_void_p, C.c_ulong]
    x.XSync.argtypes = [C.c_void_p, C.c_int]
    x.XCloseDisplay.argtypes = [C.c_void_p]
    display = x.XOpenDisplay(None)
    assert display, 'A disposable X11 display is required'
    window = x.XCreateSimpleWindow(display, x.XDefaultRootWindow(display), 0, 0, 240, 180, 0, 0, 0)
    try:
        x.XMapWindow(display, window); x.XSync(display, 0)
        frame = {'id': window, 'width': 240, 'height': 180}
        destination = Path(directory) / 'visible.png'
        linux_screenshot(frame, destination)
        assert destination.read_bytes().startswith(b'\x89PNG\r\n\x1a\n')
        x.XDestroyWindow(display, window); x.XSync(display, 0)
        window = 0
        try:
            linux_screenshot(frame, Path(directory) / 'closed.png')
        except WindowUnavailable:
            pass
        else:
            raise AssertionError('Destroyed window was captured')
        assert not (Path(directory) / 'closed.png').exists()
    finally:
        if window: x.XDestroyWindow(display, window)
        x.XCloseDisplay(display)


@unittest.skipUnless(sys.platform == 'linux' and os.environ.get('DISPLAY'), 'Requires a disposable X11 display')
class ToolWindowTests(unittest.TestCase):
    def test_closed_window_is_recoverable_and_live_pixels_are_saved(self):
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run([sys.executable, '-c',
                'from tests.test_tool_windows import probe; import sys; probe(sys.argv[1])', directory],
                capture_output=True, text=True, timeout=20)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == '__main__': unittest.main()
