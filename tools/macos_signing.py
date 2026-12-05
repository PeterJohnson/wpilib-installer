"""Sign inside-out before each native payload is embedded; notarize release bytes.

Ad-hoc mode exercises packaging in CI without acquiring release credentials.
It deliberately cannot produce a notarized or Developer ID release report.
"""
import hashlib
import json
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile


MACHO_MAGICS = {bytes.fromhex(value) for value in (
    'feedface', 'cefaedfe', 'feedfacf', 'cffaedfe',
    'cafebabe', 'bebafeca', 'cafebabf', 'bfbafeca')}
REPO = Path(__file__).resolve().parents[1]


def macho(path):
    if path.is_symlink() or not path.is_file():
        return False
    with path.open('rb') as stream:
        return stream.read(4) in MACHO_MAGICS


class MacSigning:
    def __init__(self, identity=None, profile=None, *, adhoc=False, bundle_version=None):
        if sys.platform != 'darwin':
            raise ValueError('macOS signing requires a native macOS host')
        if adhoc:
            if identity or profile:
                raise ValueError('Ad-hoc acceptance cannot use release credentials')
            identity = '-'
        elif not identity or identity == '-' or not profile:
            raise ValueError('Release signing requires a Developer ID identity and notarization profile')
        if bundle_version is not None and not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', bundle_version):
            raise ValueError('Bundle version must have three numeric components')
        if not adhoc and not bundle_version:
            raise ValueError('Release signing requires an explicit bundle version')
        self.identity, self.profile, self.adhoc = identity, profile, adhoc
        self.bundle_version = bundle_version
        self.records = []

    def info(self, executable, identifier):
        info = plistlib.loads((REPO / 'client/Info.plist').read_bytes())
        info.update(CFBundleExecutable=executable, CFBundleIdentifier=identifier)
        if self.bundle_version:
            info.update(CFBundleVersion=self.bundle_version, CFBundleShortVersionString=self.bundle_version)
        return plistlib.dumps(info)

    def verify(self, path):
        subprocess.run(['codesign', '--verify', '--strict', '--deep', '--verbose=2', str(path)],
                       check=True, timeout=120)

    def sign(self, path, *, jit=False):
        command = ['codesign', '--force', '--sign', self.identity, '--options', 'runtime',
                   '--timestamp=none' if self.adhoc else '--timestamp']
        if jit:
            command += ['--entitlements', str(REPO / 'client/macos-worker.entitlements')]
        subprocess.run([*command, str(path)], check=True, timeout=120)
        self.verify(path)

    def notarize(self, path, label, *, staple=False):
        if self.adhoc:
            return {'stage': label, 'notarization': 'not-requested-adhoc'}
        # Keep temporary archives outside the signed tree. In particular, the
        # private app's ZIP must be submitted before it becomes an opaque resource
        # in the outer launcher; notarizing that launcher alone cannot inspect it.
        with tempfile.TemporaryDirectory(prefix='wpilib-notarize-') as temporary:
            archive = Path(temporary) / (label + '.zip')
            subprocess.run(['ditto', '-c', '-k', '--keepParent', str(path), str(archive)],
                           check=True, timeout=300)
            result = subprocess.run(['xcrun', 'notarytool', 'submit', str(archive), '--wait',
                                     '--timeout', '30m', '--output-format', 'json',
                                     '--keychain-profile', self.profile],
                                    check=True, capture_output=True, text=True, timeout=1860)
            response = json.loads(result.stdout)
            if response.get('status') != 'Accepted' or not response.get('id'):
                raise ValueError('Apple did not accept notarization for ' + label)
            with archive.open('rb') as stream:
                submitted_hash = hashlib.file_digest(stream, 'sha256').hexdigest()
            record = {'stage': label, 'notarization': 'Accepted', 'submission_id': response['id'],
                      'submitted_sha256': submitted_hash}
        if staple:
            subprocess.run(['xcrun', 'stapler', 'staple', str(path)], check=True, timeout=180)
            subprocess.run(['xcrun', 'stapler', 'validate', str(path)], check=True, timeout=120)
            self.verify(path)
        return record

    def bundle(self, path, label, *, jit=False):
        path = Path(path)
        if path.is_symlink() or path.suffix != '.app' or not (path / 'Contents/Info.plist').is_file():
            raise ValueError('Signing requires a complete application bundle')
        # The manager and statically linked Qt worker have no nested bundles.
        # Fail on a changed layout rather than applying an unreviewed --deep sign.
        if any(p.suffix in ('.app', '.framework', '.xpc') for p in path.rglob('*') if p.is_dir()):
            raise ValueError('Nested signing layout requires an explicit signing order')
        binaries = sorted(p for p in path.rglob('*') if macho(p))
        if not binaries:
            raise ValueError('Application has no Mach-O code')
        for binary in binaries:
            self.sign(binary, jit=jit)
        self.sign(path, jit=jit)
        self.records.append(self.notarize(path, label, staple=True))

    def private(self, path, output):
        """Give the extracted private application a bundle that can carry a ticket."""
        path, output = Path(path), Path(output)
        app = output / 'WPILib Client.app'
        binaries = app / 'Contents/MacOS'
        resources = app / 'Contents/Resources'
        binaries.mkdir(parents=True)
        resources.mkdir()
        shutil.copy2(REPO / 'client/branding/wpilib.icns', resources / 'wpilib.icns')
        for source in sorted(path.iterdir()):
            if source.suffix in ('.pdb', '.dbg', '.dSYM'):
                continue
            # Project-reference publication includes Avalonia's compiler XML
            # documentation. NativeAOT does not load it; keep these development
            # sidecars out of the executable bundle just like debug symbols.
            if (source.is_file() and not source.is_symlink()
                    and re.fullmatch(r'Avalonia(?:\.[A-Za-z0-9]+)*\.xml', source.name)):
                continue
            if macho(source):
                shutil.copy2(source, binaries / source.name)
            elif source.name == 'WPILib-LICENSE.txt' and source.is_file() and not source.is_symlink():
                shutil.copy2(source, resources / source.name)
            elif source.name in ('avalonia-notices', 'tuf-notices', 'nuget-notices', 'ifw-notices', 'qt-notices') and source.is_dir() and not source.is_symlink():
                shutil.copytree(source, resources / source.name)
            else:
                raise ValueError('Unreviewed private macOS payload layout: ' + source.name)
        if not (binaries / 'wpilib-client').is_file():
            raise ValueError('Private application executable is missing')
        (app / 'Contents/Info.plist').write_bytes(self.info('wpilib-client', 'org.wpilib.manager.private'))
        self.bundle(app, 'private-application')

    def verify_archive(self, archive):
        """Use the launcher's ordinary ZIP/mode extraction, without ditto metadata."""
        with tempfile.TemporaryDirectory(prefix='wpilib-signature-roundtrip-') as temporary:
            root = Path(temporary).resolve()
            with zipfile.ZipFile(archive) as zipped:
                for member in zipped.infolist():
                    target = (root / member.filename).resolve()
                    if not target.is_relative_to(root) or member.is_dir():
                        raise ValueError('Unexpected native archive entry')
                    target.parent.mkdir(parents=True, exist_ok=True)
                    with zipped.open(member) as source, target.open('wb') as destination:
                        shutil.copyfileobj(source, destination)
                    target.chmod((member.external_attr >> 16) & 0o777)
            bundles = list(root.glob('*.app'))
            if len(bundles) != 1:
                raise ValueError('Expected one archived native application bundle')
            self.verify(bundles[0])
            if not self.adhoc:
                subprocess.run(['xcrun', 'stapler', 'validate', str(bundles[0])], check=True, timeout=120)

    def report(self, path):
        Path(path).write_text(json.dumps({'schema': 1,
            'mode': 'adhoc-acceptance' if self.adhoc else 'developer-id-notarized',
            'stages': self.records}, indent=2) + '\n')
