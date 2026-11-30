"""Exercise the shipped Linux GUI through AT-SPI, outside Avalonia's test hooks.

Run under Xvfb or a desktop display with /usr/bin/python3 (python3-gi and
gir1.2-atspi-2.0). A private D-Bus session and XDG directories isolate settings.
By default this checks the OS bridge. --orca adds real speech-generation checks
on a disposable desktop; neither mode establishes physical-keyboard usability.
"""
import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time

from desktop_test_runtime import private_runtime


def worker(args):
    import gi
    gi.require_version('Atspi', '2.0')
    from gi.repository import Atspi, Gio, GLib

    checks = []
    with args.app.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    report = {'schema': 1, 'platform': 'linux-x64', 'bridge': 'AT-SPI2', 'backend': args.backend,
              'application_sha256': digest, 'checks': checks}
    bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    # These properties belong only to this process's isolated session bus.
    for name in ('IsEnabled', 'ScreenReaderEnabled'):
        bus.call_sync('org.a11y.Bus', '/org/a11y/bus', 'org.freedesktop.DBus.Properties',
                      'Set', GLib.Variant('(ssv)', ('org.a11y.Status', name, GLib.Variant('b', True))),
                      None, Gio.DBusCallFlags.NONE, 10000, None)
    # libatspi can otherwise prefer a stale address from the X11 root window.
    # Bind the external probe and application to this private session's bus.
    address = bus.call_sync('org.a11y.Bus', '/org/a11y/bus', 'org.a11y.Bus',
                            'GetAddress', None, GLib.VariantType.new('(s)'),
                            Gio.DBusCallFlags.NONE, 10000, None).unpack()[0]
    os.environ['AT_SPI_BUS_ADDRESS'] = address
    listener = Atspi.EventListener.new(lambda *event: None)
    listener.register('object:state-changed:focused')
    Atspi.set_timeout(2000, 5000)

    def nodes(root):
        pending = [(root, 0)]
        count = 0
        while pending:
            node, depth = pending.pop()
            count += 1
            if count > 2000 or depth > 64:
                raise AssertionError('Unbounded accessibility tree')
            yield node
            pending.extend((node.get_child_at_index(i), depth + 1)
                           for i in reversed(range(node.get_child_count())))

    def wait_for(find, description):
        deadline = time.monotonic() + args.timeout
        while time.monotonic() < deadline:
            if process.poll() is not None:
                raise AssertionError(f'Application exited before {description}: {process.returncode}')
            while GLib.MainContext.default().pending():
                GLib.MainContext.default().iteration(False)
            value = find()
            if value is not None:
                return value
            time.sleep(0.1)
        raise AssertionError(f'Timed out waiting for {description}')

    def application():
        desktop = Atspi.get_desktop(0)
        for i in range(desktop.get_child_count()):
            node = desktop.get_child_at_index(i)
            if node.get_name() == 'WPILib Manager':
                return node
        return None

    def named(root, name, role=None):
        return next((node for node in nodes(root) if node.get_name() == name
                     and (role is None or node.get_role() == role)), None)

    def invoke(node):
        action = node.get_action_iface()
        assert action is not None and action.get_n_actions() > 0, 'Missing accessible action'
        assert action.do_action(0), 'Accessible action failed'

    config = args.work / 'network.json'
    config.write_text(json.dumps({'schema': 1, 'proxy_mode': 'manual',
                                 'proxy_url': 'http://proxy.example.org:8080'}))
    original = config.read_bytes()
    secret = 'disposable-atspi-password'
    env = {**os.environ, 'WPILIB_NETWORK_CONFIG': str(config),
           'WPILIB_PROXY_USER': 'atspi-fixture', 'WPILIB_PROXY_PASSWORD': secret}
    process = None
    resources = ExitStack()
    try:
        observer = None
        if args.orca:
            from orca_speech_probe import OrcaSpeechProbe
            observer = resources.enter_context(OrcaSpeechProbe(args, env, report))
        with (args.work / 'application.log').open('w') as log:
            process = subprocess.Popen([str(args.app), '--root', str(args.work / 'installation')],
                                       env=env, stdout=log, stderr=log, start_new_session=True)
            try:
                app = wait_for(application, 'native application registration')
                checks.append('native-application-registered')
                folder = wait_for(lambda: named(app, 'Installation folder', Atspi.Role.ENTRY), 'installation folder')
                assert folder.get_role() == Atspi.Role.ENTRY
                assert folder.get_state_set().contains(Atspi.StateType.EDITABLE)
                checks.append('named-editable-installation-folder')
                button = wait_for(lambda: named(app, 'Network settings…', Atspi.Role.PUSH_BUTTON),
                                  'network settings action')
                if observer:
                    observer.focus(folder, 'WPILib Manager', 'Installation folder', via=button)
                invoke(button)
                dialog = wait_for(lambda: named(app, 'Network settings', Atspi.Role.FRAME),
                                  'network settings dialog')
                checks.append('external-action-opens-dialog')
                password = wait_for(lambda: named(dialog, 'Proxy password for this session', Atspi.Role.PASSWORD_TEXT),
                                    'named password field')
                report['password_role'] = password.get_role_name()
                checks.append('password-has-native-protected-role')
                assert password.get_child_count() == 0, 'Password exports template contents'
                # Read any exported text interface without ever writing its content to evidence.
                text = password.get_text_iface()
                assert text is None or Atspi.Text.get_text(text, 0, -1) == '', 'Password readable through AT-SPI'
                for node in nodes(dialog):
                    assert secret not in node.get_name(), 'Password leaked into accessible names'
                    text = node.get_text_iface()
                    assert text is None or secret not in Atspi.Text.get_text(text, 0, -1), 'Password text leaked'
                checks.append('password-not-readable-through-os-bridge')
                if observer:
                    observer.focus(password, 'Network settings', 'Proxy password for this session')
                cancel = named(dialog, 'Cancel', Atspi.Role.PUSH_BUTTON)
                assert cancel is not None
                invoke(cancel)
                wait_for(lambda: True if named(app, 'Network settings', Atspi.Role.FRAME) is None
                         else None, 'dialog dismissal')
                assert config.read_bytes() == original, 'Cancel saved network settings'
                assert not (args.work / 'installation').exists(), 'Accessibility check modified installation'
                checks.append('external-cancel-preserves-settings')
                # A second modal exercises removal of the closed root and late
                # registration after the accessibility connection is already live.
                invoke(button)
                reopened = wait_for(lambda: named(app, 'Network settings', Atspi.Role.FRAME),
                                    'reopened network dialog')
                assert sum(node.get_name() == 'Network settings' and node.get_role() == Atspi.Role.FRAME
                           for node in nodes(app)) == 1, 'Duplicate or stale dialog roots'
                assert named(reopened, 'Proxy password for this session', Atspi.Role.PASSWORD_TEXT) is not None
                invoke(named(reopened, 'Cancel', Atspi.Role.PUSH_BUTTON))
                wait_for(lambda: True if named(app, 'Network settings', Atspi.Role.FRAME) is None
                         else None, 'reopened dialog dismissal')
                assert config.read_bytes() == original, 'Repeated Cancel saved settings'
                checks.append('reopened-dialog-registers-without-stale-roots')
                if observer:
                    observer.focus(button, 'WPILib Manager', 'Network settings')
                    observer.verify(secret)
            finally:
                # Stop the reader while the application still answers queries.
                resources.close()
                if process.poll() is None:
                    os.killpg(process.pid, signal.SIGTERM)
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait(timeout=10)
        report['status'] = 'passed'
    except Exception as error:
        report['status'] = 'failed'
        report['error'] = str(error)
        raise
    finally:
        resources.close()
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps(report))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, required=True)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    parser.add_argument('--backend', choices=('x11', 'wayland'), default='x11')
    parser.add_argument('--timeout', type=float, default=30)
    parser.add_argument('--orca', action='store_true', help='Also inspect real Orca speech generation with silent audio')
    parser.add_argument('--allow-test-desktop', action='store_true',
                        help='Allow screen-reader hooks and window focus on this disposable desktop')
    parser.add_argument('--orca-display', help=argparse.SUPPRESS)
    parser.add_argument('--worker', action='store_true', help=argparse.SUPPRESS)
    args = parser.parse_args()
    args.app, args.work, args.report = args.app.resolve(), args.work.resolve(), args.report.resolve()
    if sys.platform != 'linux' or not args.app.is_file() or args.timeout <= 0:
        parser.error('Requires Linux, an existing native app, and a positive timeout')
    if args.backend == 'wayland' and not os.environ.get('WAYLAND_DISPLAY'):
        parser.error('Wayland checks require an existing WAYLAND_DISPLAY and compositor')
    if args.orca and not args.allow_test_desktop:
        parser.error('--orca requires --allow-test-desktop on a disposable display')
    if args.worker:
        worker(args)
        return
    args.work.mkdir(parents=True, exist_ok=False)
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(('WPILIB_', 'PYTHON'))}
    orca_display = args.orca_display or env.get('DISPLAY')
    # Never allow a Wayland probe to pass by falling back to X11.
    env.pop('DISPLAY' if args.backend == 'wayland' else 'WAYLAND_DISPLAY', None)
    for key in ('XDG_CONFIG_HOME', 'XDG_CACHE_HOME', 'XDG_DATA_HOME'):
        directory = args.work / key.lower()
        directory.mkdir()
        env[key] = str(directory)
    env['XDG_CURRENT_DESKTOP'] = 'generic'
    env.pop('AT_SPI_BUS_ADDRESS', None)
    command = ['dbus-run-session', '--', sys.executable, str(Path(__file__).resolve()),
               '--worker', '--app', str(args.app), '--work', str(args.work),
               '--report', str(args.report), '--timeout', str(args.timeout), '--backend', args.backend]
    if args.orca:
        command.extend(['--orca', '--allow-test-desktop'])
        if orca_display:
            command.extend(['--orca-display', orca_display])
    # D-Bus isolation alone is insufficient: at-spi-bus-launcher also owns a
    # socket under XDG_RUNTIME_DIR. Do not collide with the actual desktop bus
    # or a preceding backend test. Keep Unix socket paths short and private.
    wayland = env.get('WAYLAND_DISPLAY')
    if wayland and not Path(wayland).is_absolute():
        runtime = env.get('XDG_RUNTIME_DIR')
        if not runtime:
            parser.error('Relative WAYLAND_DISPLAY requires XDG_RUNTIME_DIR')
        wayland = str(Path(runtime) / wayland)
    with private_runtime(prefix='wpilib-atspi-') as runtime:
        env['XDG_RUNTIME_DIR'] = runtime
        if wayland:
            env['WAYLAND_DISPLAY'] = wayland
        subprocess.run(command, env=env, check=True, timeout=args.timeout * 6 + 30)


if __name__ == '__main__':
    main()
