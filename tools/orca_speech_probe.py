"""Silent Orca speech-generation observer for the external AT-SPI acceptance test.

This runs the installed, unmodified screen reader with a private speech-dispatcher
and ALSA's null device. It verifies generated utterances, not audible output,
physical keyboard navigation, or the complete screen-reader user journey.
"""
from contextlib import ExitStack
import ctypes
import importlib.metadata
import os
from pathlib import Path
import re
import signal
import subprocess
import time


def activate_x11_window(title, env, *, process_id=None, timeout=30):
    # Xvfb has no window manager to activate newly mapped windows. Registration
    # on AT-SPI can precede mapping; GNOME can also give a decoration the same
    # title. Wait for the mapped client and, when available, require its PID.
    deadline = time.monotonic() + timeout
    listing = ''
    matches = []
    while time.monotonic() < deadline:
        listing = subprocess.check_output(['xwininfo', '-root', '-tree'], env=env, text=True)
        matches = []
        for line in listing.splitlines():
            if '"' + title + '"' not in line:
                continue
            window_id = line.split()[0]
            if process_id is not None:
                pid = subprocess.run(['xprop', '-id', window_id, '_NET_WM_PID'],
                                     env=env, capture_output=True, text=True)
                if pid.returncode or not re.search(r'=\s*' + str(process_id) + r'\s*$', pid.stdout):
                    continue
            state = subprocess.run(['xwininfo', '-id', window_id],
                                   env=env, capture_output=True, text=True)
            if state.returncode == 0 and 'Map State: IsViewable' in state.stdout:
                matches.append(int(window_id, 16))
        if len(matches) == 1:
            break
        time.sleep(0.1)
    else:
        raise AssertionError(f'Expected one mapped {title} window for PID {process_id}; '
                             f'found {len(matches)}. X11 tree:\n{listing}')
    window = matches[0]
    x11 = ctypes.CDLL('libX11.so.6')
    x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
    x11.XOpenDisplay.restype = ctypes.c_void_p
    x11.XSetInputFocus.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
    x11.XFlush.argtypes = [ctypes.c_void_p]
    x11.XCloseDisplay.argtypes = [ctypes.c_void_p]
    display = x11.XOpenDisplay(env['DISPLAY'].encode())
    if not display:
        raise RuntimeError('Cannot connect to the disposable X display')
    try:
        x11.XSetInputFocus(display, window, 2, 0)
        x11.XFlush(display)
    finally:
        x11.XCloseDisplay(display)


class OrcaSpeechProbe:
    def __init__(self, args, env, report):
        self.args = args
        self.env = dict(env)
        self.application_has_x11_display = bool(env.get('DISPLAY'))
        # Orca 46 still uses XKB through Xwayland on a Wayland desktop. Give
        # only the reader its display; the application's environment stays
        # unchanged and the Wayland probe still cannot fall back to X11.
        if args.orca_display:
            self.env['DISPLAY'] = args.orca_display
        self.report = report
        self.resources = ExitStack()
        self.processes = []
        self.debug = args.work / 'orca-debug.log'
        self.observations = []

    @staticmethod
    def stop(process):
        if process.poll() is None:
            os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait(timeout=5)

    def launch(self, command, name):
        log = self.resources.enter_context((self.args.work / (name + '.log')).open('w'))
        process = subprocess.Popen(command, env=self.env, stdout=log, stderr=log, start_new_session=True)
        self.resources.callback(self.stop, process)
        self.processes.append(process)
        return process

    def wait_for(self, predicate, description):
        deadline = time.monotonic() + self.args.timeout
        while time.monotonic() < deadline:
            for process in self.processes:
                if process.poll() is not None:
                    raise AssertionError(f'Screen-reader process exited before {description}: {process.returncode}')
            if predicate():
                return
            time.sleep(0.1)
        raise AssertionError('Timed out waiting for Orca: ' + description)

    def text(self):
        return self.debug.read_text(errors='replace') if self.debug.is_file() else ''

    def __enter__(self):
        try:
            # Never replace or terminate somebody's screen reader, even on a
            # different session bus. Orca's instance detection is per Unix user.
            existing = subprocess.run(['pgrep', '-u', str(os.getuid()), '-x', 'orca'],
                                      capture_output=True, text=True)
            if existing.returncode != 1:
                raise RuntimeError('Orca is already running, or its process check failed; use a disposable test desktop')
            config = self.args.work / 'speech-config'
            (config / 'modules').mkdir(parents=True)
            logs = self.args.work / 'speech-logs'
            logs.mkdir()
            # Explicit null audio also covers speech-dispatcher's fallback
            # synthesizer. Do not let any child connect to the user's audio bus.
            (config / 'speechd.conf').write_text(
                'DefaultModule "dummy"\nDisableAutoSpawn\n'
                'AudioOutputMethod "alsa"\nAudioALSADevice "null"\nLogLevel 1\n')
            socket = Path(self.env['XDG_RUNTIME_DIR']) / 'speech.sock'
            self.env.update(SPEECHD_ADDRESS='unix_socket:' + str(socket), SPEECHD_CMD='/bin/false',
                            PULSE_SERVER='unix:' + str(socket) + '.no-audio', PIPEWIRE_REMOTE='no-audio',
                            LANG='en_US.UTF-8', LANGUAGE='en', LC_ALL='en_US.UTF-8')
            self.launch(['speech-dispatcher', '-s', '-C', str(config), '-S', str(socket),
                         '-P', str(self.args.work / 'speech.pid'), '-L', str(logs), '-t', '0'], 'speech-process')
            self.wait_for(socket.exists, 'private silent speech server')
            preferences = Path(self.env['XDG_DATA_HOME']) / 'orca'
            preferences.mkdir(parents=True)
            # Orca's debug file is otherwise block buffered (128 KiB on newer
            # Python). Change only logging through its supported customization
            # file; do not synthesize speech or modify presentation behavior.
            (preferences / 'orca-customizations.py').write_text(
                'from orca import debug\n'
                'if debug.debugFile is not None:\n'
                '    debug.debugFile.reconfigure(line_buffering=True)\n')
            self.launch(['orca', '--debug-file', str(self.debug)], 'orca-process')
            self.wait_for(lambda: "SPEECH OUTPUT: 'Screen reader on." in self.text(), 'startup announcement')
            try:
                version = importlib.metadata.version('orca')
            except importlib.metadata.PackageNotFoundError:
                version = subprocess.check_output(['dpkg-query', '-W', '-f=${Version}', 'orca'], text=True).strip()
            self.report['screen_reader'] = {
                'name': 'Orca', 'version': version, 'output': 'generated speech with null audio',
                'input': 'external AT-SPI focus and actions', 'observations': self.observations,
                'application_has_x11_display': self.application_has_x11_display,
                'reader_has_x11_display': bool(self.env.get('DISPLAY')),
            }
            return self
        except BaseException:
            self.resources.close()
            raise

    def focus(self, node, window, label, via=None):
        offset = len(self.text())
        import gi
        gi.require_version('Atspi', '2.0')
        from gi.repository import Atspi
        root = node
        for _ in range(64):
            if root.get_role() == Atspi.Role.FRAME:
                break
            root = root.get_parent()
            assert root is not None, 'Focused control has no native frame'
        else:
            raise AssertionError('Unbounded accessible parent chain')

        def active():
            root.clear_cache()
            return root.get_state_set().contains(Atspi.StateType.ACTIVE)

        # A real desktop normally activates the window itself. Avoid forcing
        # focus again (or confusing its decorations with the client window).
        if self.args.backend == 'x11' and not active():
            process_id = root.get_process_id()
            assert process_id > 0, 'Native accessible frame has no process ID'
            activate_x11_window(window, self.env, process_id=process_id, timeout=self.args.timeout)

        # Wayland activation arrives asynchronously after registration. Orca
        # correctly ignores focus events from an inactive window; wait before
        # requesting the field, rather than treating a missed event as silence.
        self.wait_for(active, window + ' activation')
        # The initial field may already hold focus before Orca observes window
        # activation. Move through another real control to require a fresh event.
        if via is not None:
            assert via.get_component_iface().grab_focus(), 'Intermediate focus request failed'
        assert node.get_component_iface().grab_focus(), 'External focus request failed'
        self.wait_for(lambda: any(label in line for line in self.text()[offset:].splitlines()
                                  if 'SPEECH OUTPUT:' in line), label)
        self.observations.append(label)

    def verify(self, secret):
        text = self.text()
        assert secret not in text, 'Session password leaked into the screen-reader log'
        utterances = [line.split('SPEECH OUTPUT:', 1)[1] for line in text.splitlines() if 'SPEECH OUTPUT:' in line]
        assert any('password text' in line.lower() for line in utterances), 'Orca did not announce protected password semantics'
        # These are implementation class names, never meaningful UI labels. A
        # normal role announcement such as "panel" is deliberately not rejected.
        assert not any(re.search(r'\b(?:VisualLayerManager|StackPanel|DockPanel|ContentPresenter|ScrollContentPresenter)\b', line)
                       for line in utterances), 'Orca announced internal layout class names'
        self.report['checks'].extend(['orca-announces-focused-fields', 'orca-announces-protected-password',
                                      'orca-password-not-disclosed', 'orca-omits-layout-class-names'])

    def __exit__(self, *exception):
        return self.resources.__exit__(*exception)


if __name__ == '__main__':
    import argparse
    parser = argparse.ArgumentParser(description='Focus the owned nested compositor on a disposable X display')
    parser.add_argument('--allow-test-desktop', required=True, action='store_true')
    parser.add_argument('title')
    args = parser.parse_args()
    activate_x11_window(args.title, os.environ)
