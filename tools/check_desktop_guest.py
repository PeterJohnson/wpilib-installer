"""Stdlib-only driver autostarted in a newly installed Ubuntu Desktop VM.
Python is preinstalled OS test tooling; the delivered manager runs with an empty PATH.
"""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time
import traceback
import xml.etree.ElementTree as ET
import zipfile

BASE = {'libc.so.6', 'libm.so.6', 'libpthread.so.0', 'libdl.so.2', 'librt.so.1',
        'libutil.so.1', 'libresolv.so.2', 'ld-linux-x86-64.so.2', 'libgcc_s.so.1'}


def sha(p): return hashlib.sha256(Path(p).read_bytes()).hexdigest()


def manifest(p):
    with zipfile.ZipFile(p) as z:
        return {p['id']: p for n in z.namelist() if n.endswith('/release.json')
                for p in json.loads(z.read(n))['signed']['packages']}


def inventory(root):
    return {p.findtext('Name'): p.findtext('Version') for p in ET.parse(root/'components.xml').getroot().findall('Package')}


def verify(root, packages, expected):
    assert set(inventory(root)) == expected, inventory(root)
    for component, version in inventory(root).items():
        p = packages[component]
        assert version == p['version'], (component, version, p['version'])
        for name in p['owned_files']:
            f = root/name; r = p['file_records'][name]
            if r['type'] == 'symlink': assert f.is_symlink() and os.readlink(f) == r['target'], name
            else:
                assert not f.is_symlink() and f.stat().st_size == r['size'] and sha(f) == r['sha256'], name
                assert bool(f.stat().st_mode & 0o111) == r['executable'], name


def main(shared):
    result = {'schema': 1, 'checks': [], 'session': {k: os.environ.get(k) for k in ['XDG_SESSION_TYPE','DISPLAY','WAYLAND_DISPLAY']},
              'application_sha256': sha(shared/'wpilib-manager'), 'os_release': Path('/etc/os-release').read_text(),
              'kernel_cmdline': Path('/proc/cmdline').read_text(),
              'root_mount': next(line for line in Path('/proc/mounts').read_text().splitlines() if line.split()[1] == '/'),
              'network_interfaces': sorted(p.name for p in Path('/sys/class/net').iterdir()),
              'test_tooling': 'OS Python, preinstalled GI/AT-SPI, Orca and silent speech-dispatcher; no guest packages installed; lifecycle client PATH empty'}
    work = Path.home()/'wpilib-acceptance'; work.mkdir()
    (shared/'base-packages.txt').write_text(subprocess.check_output(['/usr/bin/dpkg-query','-W'],text=True))
    assert result['network_interfaces'] == ['lo'], result
    assert result['root_mount'].split()[2] == 'ext4', result['root_mount']
    assert os.environ.get('WAYLAND_DISPLAY') and os.environ.get('DISPLAY'), result
    initial, current = manifest(shared/'baseline.zip'), manifest(shared/'candidate.zip')
    primary = next(n for n in initial if n.endswith('.elastic'))
    secondary = next(n for n in initial if n.endswith('.advantagescope'))
    real = all(p.get('upstream') for p in initial.values()) and all(p.get('upstream') for p in current.values())
    config = json.loads((shared/'acceptance.json').read_text())
    assert not config['require_real'] or real, 'Real upstream packages required'
    if real:
        assert set(initial) == set(current) == {primary, secondary}
        assert all(initial[n]['version'] != current[n]['version'] for n in initial)
    expected = {primary, secondary}
    while True:
        expanded = expected | {d for n in expected for d in initial[n].get('dependencies', {})}
        if expanded == expected: break
        expected = expanded
    result['real_packages'] = real
    result['bundles'] = {n:sha(shared/(n+'.zip')) for n in ['baseline','candidate']}
    result['packages'] = {n:{'baseline':initial[n]['version'],'candidate':current[n]['version'],
        'baseline_upstream':initial[n].get('upstream'), 'candidate_upstream':current[n].get('upstream'),
        'baseline_files':len(initial[n]['owned_files']), 'candidate_files':len(current[n]['owned_files'])} for n in sorted(expected)}
    # Stage each independent backend case, then remove the shared input copies.
    for backend in ['wayland','x11']:
        case = work/backend; case.mkdir()
        (case/'download').mkdir(); (case/'usb').mkdir()
        shutil.copy2(shared/'wpilib-manager',case/'download/wpilib-manager')
        for name in ['baseline','candidate']:shutil.copy2(shared/(name+'.zip'),case/'usb'/(name+'.zip'))
    for name in ['wpilib-manager','baseline.zip','candidate.zip']:(shared/name).unlink()
    env = {k:v for k,v in os.environ.items() if not k.startswith(('PYTHON','CARGO','RUSTUP','VIRTUAL_ENV','WPILIB_'))}
    for k in ['LD_LIBRARY_PATH','LIBGL_DRIVERS_PATH','LIBGL_ALWAYS_SOFTWARE','GALLIUM_DRIVER','__GLX_VENDOR_LIBRARY_NAME','__EGL_VENDOR_LIBRARY_FILENAMES','FONTCONFIG_FILE','FONTCONFIG_PATH']:
        env.pop(k, None)
    env['PATH'] = '/no-external-runtimes'
    result['client_environment'] = {k:v for k,v in env.items() if k in ['PATH','DISPLAY','WAYLAND_DISPLAY'] or k.startswith(('LD_','LIBGL','GALLIUM','__EGL','FONTCONFIG'))}
    for backend in ['wayland','x11']:
        case = work/backend
        download = case/'download'
        usb = case/'usb'
        app = download/'wpilib-manager'; root = case/'installation'
        child_env = env.copy()
        child_env.pop('DISPLAY' if backend == 'wayland' else 'WAYLAND_DISPLAY',None)
        child_env['LD_DEBUG'] = 'libs'

        # The external probe uses stock OS test libraries and its own D-Bus
        # session. Lifecycle invocations below still use an empty client PATH.
        probe_env = child_env.copy()
        probe_env.pop('LD_DEBUG', None)
        probe_env['PATH'] = '/usr/bin:/bin'
        # Orca 46 needs the desktop's Xwayland display for modifier setup.
        # The probe removes this from the native Wayland application's env.
        if backend == 'wayland' and 'DISPLAY' in env:
            probe_env['DISPLAY'] = env['DISPLAY']
        probe_report = shared / (backend + '-atspi-report.json')
        with (shared / (backend + '-atspi.log')).open('w') as probe_log:
            probe = subprocess.run(['/usr/bin/python3', str(shared / 'check_client_atspi.py'),
                                    '--backend', backend, '--orca', '--allow-test-desktop', '--app', str(app),
                                    '--work', str(case / 'atspi'), '--report', str(probe_report)],
                                   env=probe_env, stdout=probe_log, stderr=subprocess.STDOUT, timeout=300)
        if (case / 'atspi/application.log').exists():
            shutil.copy2(case / 'atspi/application.log', shared / (backend + '-atspi-application.log'))
        for name in ('orca-debug.log', 'orca-process.log', 'speech-process.log'):
            source = case / 'atspi' / name
            if source.exists():
                shutil.copy2(source, shared / (backend + '-' + name))
        assert probe.returncode == 0, (backend, 'external AT-SPI probe failed')
        accessibility = json.loads(probe_report.read_text())
        assert accessibility['status'] == 'passed' and accessibility['backend'] == backend, accessibility
        assert accessibility['application_sha256'] == result['application_sha256'], accessibility
        result['checks'].append({'name': backend + '-native-accessibility', 'passed': True,
                                 'checks': accessibility['checks']})

        def invoke(name, command=None, *extra, gui=True, worker=False):
            label = backend+'-'+name
            path = shared/(label+'.json')
            trace = case/(name+'-loader')
            args = [str(app),'--root',str(root)]
            if gui:
                args += ['--ui-test-report',str(path)]
                if command:args += ['--ui-test-command',command]
            else:args += ['--command',command]
            start = time.monotonic()
            p = subprocess.run([*args,*map(str,extra)],env={**child_env,'LD_DEBUG_OUTPUT':str(trace)},
                               cwd=case,capture_output=True,text=True,timeout=900)
            (shared/(label+'.log')).write_text(p.stdout+'\n'+p.stderr)
            assert p.returncode == 0, (label,p.stdout,p.stderr)
            value = json.loads(path.read_text()) if gui else json.loads(p.stdout)
            if gui:
                first = json.loads(path.with_suffix('.startup.json').read_text())
                assert first['native_window'] and first['elapsed_ms'] < 30000, first
                for suffix in ('startup', 'final', 'compact', 'compact-details'):
                    frame = value if suffix == 'final' else json.loads(path.with_suffix('.' + suffix + '.json').read_text())
                    assert frame['status_visible'] and frame['actions_visible'], frame
                    if frame['details_expanded']:
                        assert frame['details_visible'], frame
                assert Path(first['screenshot']).stat().st_size > 5000
                assert value['error'] is None, value
                if command:assert value['result']['status'] == 'ok',value
            else: assert value['status'] == 'ok',value
            manager_libs, worker_libs = set(), set()
            for log in case.glob(name+'-loader.*'):
                text = log.read_text()
                is_worker = bool(re.search(r'initialize program: .*?(?:/engine|/\.wpilib-engine)\s',text))
                paths = re.findall(r'calling init: (\S+)',text)
                for library in paths:
                    if is_worker:
                        if Path(library).name not in BASE:
                            assert '/.installation.operation/qt-worker/runtime/lib/' in library, (label,library)
                        worker_libs.add(library)
                    else:
                        assert '/.installation.operation/qt-worker/' not in library, (label,library)
                        if '/wpilib-csharp-app-' in library and '/x11-compat/' in library:
                            assert backend == 'x11' and Path(library).name in ['libxcb-xkb.so.1','libxkbcommon.so.0','libxkbcommon-x11.so.0'], (label,library)
                        elif '/wpilib-csharp-app-' in library:
                            assert Path(library).name in ['libSkiaSharp.so','libHarfBuzzSharp.so','libssl.so.3','libcrypto.so.3'], (label,library)
                        else:
                            assert library.startswith(('/lib/','/lib64/','/usr/lib/')), (label,library)
                        manager_libs.add(library)
                shutil.copy2(log,shared/(backend+'-'+log.name+'.log'))
            assert bool(worker_libs) == worker,(label,worker_libs)
            if gui:
                assert any(Path(p).name in ['libGL.so.1','libEGL.so.1'] for p in manager_libs),manager_libs
            result['checks'].append({'name':label,'passed':True,'wall_seconds':round(time.monotonic()-start,3),
                                     'manager_libraries':sorted(manager_libs),'worker_libraries':sorted(worker_libs)})
            (shared/'progress.json').write_text(json.dumps(result,indent=2))
            return value

        invoke('startup')
        invoke('offline-install','install','--bundle',usb/'baseline.zip','--package',primary,'--package',secondary,'--accept-licenses',worker=True)
        verify(root, initial, expected)
        shutil.rmtree(download);(usb/'baseline.zip').unlink();app=root/'wpilib-manager'
        invoke('installed-startup')
        if real:
            from check_linux_sandbox_guest import check as check_sandbox
            invoke('sandbox-review', 'linux-sandbox-setup')
            result['checks'].append(check_sandbox(app, root, shared, backend, probe_env))
        invoke('cached-verification','verify',gui=False)
        found=invoke('discover-updates','check-updates','--bundle',usb/'candidate.zip',gui=False)
        assert {p['id'] for p in found['updates']} == {n for n in inventory(root) if initial[n]['version'] != current[n]['version']}
        invoke('offline-upgrade','update','--bundle',usb/'candidate.zip','--accept-licenses',worker=True)
        verify(root,current, expected)
        obsolete = {f for n in expected for f in initial[n]['owned_files']} - {f for n in expected for f in current[n]['owned_files']}
        for name in obsolete:assert not (root/name).exists() and not (root/name).is_symlink(), name
        (usb/'candidate.zip').unlink()
        invoke('cached-remove','remove','--package',secondary,'--accept-licenses',worker=True)
        assert set(inventory(root)) == expected - {secondary}
        for name in current[secondary]['owned_files']:
            assert not (root/name).exists() and not (root/name).is_symlink(), name
        invoke('cached-reinstall','install','--package',secondary,'--accept-licenses',gui=False,worker=True)
        verify(root,current, expected)
        if real:
            invoke('cached-remove-elastic','remove','--package',primary,'--accept-licenses',worker=True)
            assert set(inventory(root)) == expected - {primary}
            for name in current[primary]['owned_files']:
                assert not (root/name).exists() and not (root/name).is_symlink(), name
            invoke('cached-reinstall-elastic','install','--package',primary,'--accept-licenses',gui=False,worker=True)
            verify(root,current, expected)
        userfile=root/'user-project.txt';userfile.write_text('Preserved')
        invoke('uninstall-all','uninstall','--accept-licenses',worker=True)
        assert not inventory(root) and userfile.read_text()=='Preserved'
        invoke('reinstall-after-uninstall','install','--package',primary,'--package',secondary,'--accept-licenses',gui=False,worker=True)
        verify(root,current,expected)
        invoke('final-cached-verification','verify',gui=False)
        assert not download.exists() and not list(usb.iterdir())
        result.setdefault('maintenance_without_media', {})[backend] = {
            'original_installer_removed':not download.exists(), 'bundles_removed':not list(usb.iterdir()),
            'shared_inputs_removed':all(not (shared/n).exists() for n in ['wpilib-manager','baseline.zip','candidate.zip']),
            'inventory':inventory(root), 'obsolete_files_checked':len(obsolete)}
    result['status']='passed'
    return result


if __name__ == '__main__':
    shared=Path('/mnt/wpilib-test')
    # An autostart entry can be invoked again after a session restart.
    if not (shared/'report.json').exists():
        try: result=main(shared)
        except BaseException:
            result={'status':'failed','error':traceback.format_exc()}
        tmp=shared/'report.json.tmp';tmp.write_text(json.dumps(result,indent=2)+'\n');tmp.replace(shared/'report.json')
