"""Capture populated high-contrast reviews and settings on a packaged client.

Palette overrides are report-only and do not change the host theme. This checks
native rendering and dialog contracts, not OS preference detection or speech.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import zipfile


def check(args):
    app, bundle, work, report = (getattr(args, name).resolve() for name in ('app', 'bundle', 'work', 'report'))
    work.mkdir(parents=True, exist_ok=False)
    report.parent.mkdir(parents=True, exist_ok=True)
    with bundle.open('rb') as stream:
        bundle_hash = hashlib.file_digest(stream, 'sha256').hexdigest()
    with app.open('rb') as stream:
        app_hash = hashlib.file_digest(stream, 'sha256').hexdigest()
    with zipfile.ZipFile(bundle) as archive:
        packages = [p['id'] for name in archive.namelist() if name.endswith('/release.json')
                    for p in json.loads(archive.read(name))['signed']['packages']]
    package = next(name for name in packages if name.endswith('.elastic'))
    result = {'schema': 1, 'platform': sys.platform, 'application_sha256': app_hash,
              'bundle_sha256': bundle_hash, 'checks': []}
    env = {key: value for key, value in os.environ.items() if not key.startswith(('WPILIB_', 'PYTHON'))}
    config = work / 'network.json'
    config.write_text(json.dumps({'schema': 1, 'proxy_mode': 'manual', 'proxy_url': 'http://proxy.example.org:8080'}))
    original = config.read_bytes()
    env.update(WPILIB_NETWORK_CONFIG=str(config), WPILIB_PROXY_USER='palette-fixture',
               WPILIB_PROXY_PASSWORD='disposable-palette-password')
    try:
        for palette in ('light', 'dark'):
            for scenario, command in [('review', 'verify,install'), ('network', 'network-settings')]:
                name = palette + '-' + scenario
                ui = work / (name + '.json')
                root = work / (name + '-installation')
                with (work / (name + '.log')).open('w') as log:
                    subprocess.run([str(app), '--root', str(root), '--bundle', str(bundle),
                                    '--package', package, '--ui-test-report', str(ui),
                                    '--ui-test-command', command, '--ui-test-contrast', palette],
                                   env=env, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=180)
                for phase in ('startup', 'final', 'compact', 'compact-details'):
                    frame = json.loads((ui if phase == 'final' else ui.with_suffix('.' + phase + '.json')).read_text())
                    assert frame['error'] is None and frame['native_window'], frame
                    assert frame['ui_contrast'] == 'high-contrast-' + palette, frame
                    background = ('black', '#ff000000') if palette == 'dark' else ('white', '#ffffffff')
                    foreground = ('white', '#ffffffff') if palette == 'dark' else ('black', '#ff000000')
                    assert frame['ui_background'].lower() in background, frame
                    assert frame['ui_foreground'].lower() in foreground, frame
                    assert frame['status_visible'] and frame['actions_visible'], frame
                    assert Path(frame['screenshot']).is_file(), frame
                if scenario == 'review':
                    review = json.loads(ui.with_suffix('.review-ui.json').read_text())
                    assert review['license_count'] > 0 and review['license_text_loaded'], review
                    assert review['license_tab_keyboard'] and not review['apply_enabled'], review
                    suffixes = ('review', 'review-licenses', 'review-compact')
                else:
                    review = json.loads(ui.with_suffix('.network-settings-ui.json').read_text())
                    assert review['manual_proxy_fields_enabled'] and review['footer_visible'], review
                    assert review['password_masked'] and review['password_accessibility_protected'], review
                    assert not review['configuration_saved'] and config.read_bytes() == original, review
                    suffixes = ('network-settings', 'network-settings-compact')
                assert review['keyboard_accessibility'], review
                for suffix in suffixes:
                    assert ui.with_suffix('.' + suffix + '.png').stat().st_size > 5000, suffix
                assert not root.exists(), 'Cancelled review created an installation'
                result['checks'].append(name)
        result['status'] = 'passed'
    except Exception as error:
        result['status'] = 'failed'
        result['error'] = str(error)
        raise
    finally:
        report.write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('app', 'bundle', 'work', 'report'):
        parser.add_argument('--' + name, type=Path, required=True)
    check(parser.parse_args())
