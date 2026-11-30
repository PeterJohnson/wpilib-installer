"""Exercise Linux contrast preference changes through an isolated settings portal.

The service is test tooling only. It never changes the host's desktop settings.
The application must receive real D-Bus settings and render each transition;
--ui-test-contrast is deliberately not used.
"""
import argparse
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
    gi.require_version('Gio', '2.0')
    from gi.repository import Gio, GLib

    connection = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    namespace = 'org.freedesktop.appearance'
    interface = 'org.freedesktop.portal.Settings'
    settings = {'color-scheme': GLib.Variant('u', 2), 'contrast': GLib.Variant('u', 0),
                'accent-color': GLib.Variant('(ddd)', (0.0, 0.2, 0.8))}
    calls = []
    xml = '''<node><interface name="org.freedesktop.portal.Settings">
      <method name="ReadOne"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
      <method name="Read"><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
      <property name="version" type="u" access="read"/>
      <signal name="SettingChanged"><arg type="s"/><arg type="s"/><arg type="v"/></signal>
    </interface></node>'''

    def method(_connection, _sender, _path, _interface, name, parameters, invocation):
        group, key = parameters.unpack()
        calls.append([name, group, key])
        if group != namespace or key not in settings:
            invocation.return_dbus_error('org.freedesktop.portal.Error.NotFound', 'Unknown fixture setting')
            return
        value = settings[key]
        if name == 'Read':
            value = GLib.Variant('v', value)
        invocation.return_value(GLib.Variant('(v)', (value,)))

    node = Gio.DBusNodeInfo.new_for_xml(xml)
    registration = connection.register_object('/org/freedesktop/portal/desktop', node.interfaces[0],
                                               method, lambda *_: GLib.Variant('u', 2), None)
    owned = []
    owner = Gio.bus_own_name_on_connection(connection, 'org.freedesktop.portal.Desktop',
                                          Gio.BusNameOwnerFlags.NONE,
                                          lambda *_: owned.append(True), lambda *_: owned.append(False))
    process = None

    def wait_for(predicate, description):
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            while GLib.MainContext.default().pending():
                GLib.MainContext.default().iteration(False)
            if predicate():
                return
            if process is not None and process.poll() is not None:
                raise AssertionError(f'Application exited before {description}: {process.returncode}')
            time.sleep(0.05)
        raise AssertionError('Timed out waiting for ' + description)

    def change(key, value):
        settings[key] = GLib.Variant('u', value)
        connection.emit_signal(None, '/org/freedesktop/portal/desktop', interface, 'SettingChanged',
                               GLib.Variant('(ssv)', (namespace, key, settings[key])))

    with args.app.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    report = {'schema': 1, 'backend': args.backend, 'checks': [], 'application_sha256': digest}
    ui_report = args.work / 'ui.json'
    try:
        wait_for(lambda: owned, 'private settings portal ownership')
        assert owned[0], 'Could not own the isolated settings portal'
        with (args.work / 'application.log').open('w') as log:
            process = subprocess.Popen([str(args.app), '--root', str(args.work / 'installation'),
                                        '--ui-test-report', str(ui_report), '--ui-test-command', 'contrast-changes'],
                                       stdout=log, stderr=log, start_new_session=True)
            startup = ui_report.with_suffix('.startup.json')
            wait_for(lambda: startup.exists() and any(c[2] == 'contrast' for c in calls), 'initial portal read')
            for phase, scheme, contrast, expected in [
                ('contrast-dark', 1, 1, 'high-contrast-dark'),
                ('contrast-light', 2, 1, 'high-contrast-light'),
                ('contrast-normal', 2, 0, 'normal'),
            ]:
                change('color-scheme', scheme)
                change('contrast', contrast)
                capture = ui_report.with_suffix('.' + phase + '.json')
                wait_for(capture.exists, phase)
                value = json.loads(capture.read_text())
                assert value['ui_contrast'] == expected and value['native_window'], value
                assert value['status_visible'] and value['actions_visible'], phase
                assert Path(value['screenshot']).is_file(), phase
                if contrast:
                    assert value['ui_background'].lower() in (('black', '#ff000000') if scheme == 1 else ('white', '#ffffffff')), value
                    assert value['ui_foreground'].lower() in (('white', '#ffffffff') if scheme == 1 else ('black', '#ff000000')), value
                report['checks'].append(phase)
            wait_for(lambda: process.poll() is not None, 'successful application exit')
            assert process.returncode == 0
            final = json.loads(ui_report.read_text())
            assert final['error'] is None, final
            assert final['ui_contrast'] == 'normal', final
            report['checks'].append('normal-theme-restored-without-restart')
        report['status'] = 'passed'
    except Exception as error:
        report['status'] = 'failed'
        report['error'] = str(error)
        raise
    finally:
        if process is not None and process.poll() is None:
            os.killpg(process.pid, signal.SIGTERM)
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                os.killpg(process.pid, signal.SIGKILL)
                process.wait(timeout=10)
        Gio.bus_unown_name(owner)
        connection.unregister_object(registration)
        report['portal_reads'] = calls
        args.report.write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps(report))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('app', 'work', 'report'):
        parser.add_argument('--' + name, required=True, type=Path)
    parser.add_argument('--backend', choices=('x11', 'wayland'), default='x11')
    parser.add_argument('--worker', action='store_true', help=argparse.SUPPRESS)
    args = parser.parse_args()
    args.app, args.work, args.report = args.app.resolve(), args.work.resolve(), args.report.resolve()
    if sys.platform != 'linux' or not args.app.is_file():
        parser.error('Requires Linux and an existing application')
    if args.backend == 'wayland' and not os.environ.get('WAYLAND_DISPLAY'):
        parser.error('Wayland checks require an existing compositor')
    if args.worker:
        worker(args)
        return
    args.work.mkdir(parents=True, exist_ok=False)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    env = {key: value for key, value in os.environ.items() if not key.startswith(('WPILIB_', 'PYTHON'))}
    env.pop('DISPLAY' if args.backend == 'wayland' else 'WAYLAND_DISPLAY', None)
    env.pop('AT_SPI_BUS_ADDRESS', None)
    for key in ('XDG_CONFIG_HOME', 'XDG_CACHE_HOME', 'XDG_DATA_HOME'):
        directory = args.work / key.lower()
        directory.mkdir()
        env[key] = str(directory)
    wayland = env.get('WAYLAND_DISPLAY')
    if wayland and not Path(wayland).is_absolute():
        runtime = env.get('XDG_RUNTIME_DIR')
        if not runtime:
            parser.error('Relative WAYLAND_DISPLAY requires XDG_RUNTIME_DIR')
        wayland = str(Path(runtime) / wayland)
    with private_runtime(prefix='wpilib-contrast-') as runtime:
        env['XDG_RUNTIME_DIR'] = runtime
        if wayland:
            env['WAYLAND_DISPLAY'] = wayland
        subprocess.run(['dbus-run-session', '--', sys.executable, str(Path(__file__).resolve()),
                        '--worker', '--app', str(args.app), '--work', str(args.work),
                        '--report', str(args.report), '--backend', args.backend], env=env, check=True, timeout=240)


if __name__ == '__main__':
    main()
