"""Authenticated references to upstream archives that must not be rehosted.

Registry authority approves origins; a publisher binds a direct URL and browser
filename to an ordinary signed file digest/length. Redirects are not implicit
additional authority. The publisher verifies upstream bytes in a private staging
workspace, but neither those bytes nor extracted payloads enter its public output.
"""
from pathlib import Path
import re
import shutil
import tempfile
from urllib.error import HTTPError
from urllib.parse import urlsplit, urlunsplit
from urllib.request import HTTPRedirectHandler, build_opener

from .common import cached_file, digest, safe_path


def origin(url):
    if (not isinstance(url, str) or not url.isascii() or len(url) > 8192
            or any(ord(c) <= 32 or ord(c) == 127 or c == '\\' for c in url)):
        raise ValueError('Invalid external archive URL')
    value = urlsplit(url)
    if (not value.hostname or not re.fullmatch(r'[a-z0-9.:-]+', value.hostname)
            or value.username is not None or value.password is not None or '#' in url
            or value.scheme not in ('http', 'https')
            or (value.scheme == 'http' and value.hostname not in ('127.0.0.1', 'localhost', '::1'))
            or (value.port is not None and not 1 <= value.port <= 65535)):
        raise ValueError('External archives require HTTPS or explicit loopback test origins')
    return urlunsplit((value.scheme, value.netloc.lower(), '', '', ''))


def validate_origins(values):
    if (not isinstance(values, list) or any(not isinstance(value, str) for value in values)
            or len(values) != len(set(values))):
        raise ValueError('External origins must be a list without duplicates')
    for value in values:
        if origin(value) != value:
            raise ValueError('External origin must be canonical and contain no path or query')


def validate_source(source, policy):
    if not isinstance(source, dict) or set(source) != {'url', 'download_name'}:
        raise ValueError('External source requires a URL and browser download name')
    allowed = policy.get('external_origins', [])
    validate_origins(allowed)
    if origin(source['url']) not in allowed:
        raise ValueError('External archive origin is not authorized by the registry')
    name = source['download_name']
    if (not isinstance(name, str) or len(name) > 200
            or not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._-]*\.(zip|tar\.gz)', name)
            or re.fullmatch(r'con|prn|aux|nul|com[1-9]|lpt[1-9]', name.split('.')[0], re.I)):
        raise ValueError('Invalid external browser download name')


def validate_file(record):
    if (not isinstance(record, dict) or set(record) != {'size', 'sha256'}
            or type(record['size']) is not int or not 0 < record['size'] <= 32 * 1024**3
            or not isinstance(record['sha256'], str) or not re.fullmatch(r'[0-9a-f]{64}', record['sha256'])):
        raise ValueError('External archive requires an exact signed file record')


def validate_release(manifest, policy):
    if type(manifest.get('schema')) is not int:
        raise ValueError('Invalid release schema')
    external = manifest.get('external_files', {})
    if manifest.get('schema') == 1:
        if 'external_files' in manifest:
            raise ValueError('External archives require release schema 2')
        return
    if manifest.get('schema') != 2 or not isinstance(external, dict) or not external:
        raise ValueError('Unsupported release schema or empty external archive set')
    for name, source in external.items():
        safe_path(name)
        validate_source(source, policy)
        record = manifest['files'].get(name)
        validate_file(record)
        # Only publisher component data archives can be external. validate_index
        # additionally proves every name is a DownloadableArchives entry.
        if not any(name.startswith(p['id'] + '/' + p['version'])
                   and name.endswith(('.zip', '.tar.gz')) for p in manifest['packages']):
            raise ValueError('External source is not a component data archive')


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, *_args, **_kwargs):
        return None


def open_direct(url, timeout):
    origin(url)
    opener = build_opener(NoRedirects())
    opener.addheaders = [('User-Agent', 'WPILibInstaller-Publisher/0.1 (+https://github.com/PeterJohnson/wpilib-installer)')]
    try:
        return opener.open(url, timeout=timeout)
    except HTTPError as error:
        error.close()
        raise


def acquire(source, record, cache, *, online=False, local=None):
    validate_file(record)
    if local is not None:
        # Copy through a private, length-bounded file. Never hand Qt a mutable
        # USB path or trust an earlier hash of bytes that were copied later.
        import hashlib
        import os
        cache = Path(cache)
        cache.mkdir(parents=True, exist_ok=True)
        fd, pending = tempfile.mkstemp(prefix='.sidecar-', dir=cache)
        try:
            with os.fdopen(fd, 'wb') as out, Path(local).open('rb') as incoming:
                hasher, length = hashlib.sha256(), 0
                while chunk := incoming.read(min(1024 * 1024, record['size'] - length + 1)):
                    length += len(chunk)
                    if length > record['size']:
                        raise ValueError('External sidecar exceeds its signed length')
                    hasher.update(chunk)
                    out.write(chunk)
            if length != record['size'] or hasher.hexdigest() != record['sha256']:
                raise ValueError('External sidecar differs from its signed digest/length')
            os.replace(pending, cache / record['sha256'])
        finally:
            Path(pending).unlink(missing_ok=True)
    if online:
        return cached_file('', source['download_name'], record, cache,
                           url=source['url'], opener=open_direct)
    # Cache replay is explicit and does not invoke an opener, including on a
    # missing or corrupt entry. Locally supplied sidecars take the verified path above.
    path = Path(cache) / record['sha256']
    if not path.is_file() or path.stat().st_size != record['size'] or digest(path) != record['sha256']:
        raise ValueError('External archives require explicit upstream or offline sidecar acquisition')
    return path


def stage(descriptor, expected, policy, destination, *, local=None):
    if not isinstance(descriptor, dict) or set(descriptor) - {'text_replacements'} != {'url', 'download_name', 'prefix', 'size', 'sha256'}:
        raise ValueError('External archive requires URL, download name, prefix, size and sha256')
    source = {key: descriptor[key] for key in ('url', 'download_name')}
    validate_source(source, policy)
    record = {key: descriptor[key] for key in ('size', 'sha256')}
    validate_file(record)
    # No extracted producer payload or downloaded archive is needed in release.tar.
    # All input bytes stay in this private verification workspace.
    with tempfile.TemporaryDirectory(prefix='ifw-external-input-') as tmp:
        root = Path(tmp)
        cached = acquire(source, record, root / 'cache', local=local, online=local is None)
        local = root / source['download_name']
        shutil.copyfile(cached, local)
        from .data_archives import stage as stage_data
        archive = stage_data({'path': local.name, 'prefix': descriptor['prefix'], **record}, root,
                             expected, destination, replacements=descriptor.get('text_replacements'))
    return archive


def downloads(snapshots):
    """Canonical browser/sidecar requirements derived from signed releases."""
    values = []
    for snapshot in snapshots:
        for name, source in snapshot.manifest.get('external_files', {}).items():
            values.append({'publisher': snapshot.publisher, 'package': name.split('/')[0],
                           'file': name, **source, **snapshot.manifest['files'][name]})
    return sorted(values, key=lambda value: (value['publisher'], value['file']))


def validate_downloads(values, registry):
    if not isinstance(values, list):
        raise ValueError('Invalid external download list')
    seen, names = set(), {}
    for value in values:
        if not isinstance(value, dict) or set(value) != {'publisher', 'package', 'file', 'url', 'download_name', 'size', 'sha256'}:
            raise ValueError('Invalid external download record')
        publisher = value['publisher']
        if not isinstance(publisher, str) or publisher not in registry['repositories']:
            raise ValueError('Unknown external download publisher')
        policy = registry['repositories'][publisher]
        validate_source({key: value[key] for key in ('url', 'download_name')}, policy)
        validate_file({key: value[key] for key in ('size', 'sha256')})
        safe_path(value['file'])
        if value['package'] not in policy['components'] or not value['file'].startswith(value['package'] + '/'):
            raise ValueError('External download component is not owned by its publisher')
        identity = (publisher, value['file'])
        if identity in seen:
            raise ValueError('Duplicate external download')
        seen.add(identity)
        filename, content = value['download_name'].casefold(), (value['size'], value['sha256'])
        if filename in names and names[filename] != content:
            raise ValueError('External download filenames refer to different archives')
        names[filename] = content
    if values != sorted(values, key=lambda value: (value['publisher'], value['file'])):
        raise ValueError('External download list is not canonical')


def verify_bundle(manifest, snapshots, registry):
    required = downloads(snapshots)
    validate_downloads(required, registry)
    if required:
        if manifest.get('schema') != 4 or manifest.get('external_downloads') != required:
            raise ValueError('Bundle external downloads differ from its signed releases')
    elif manifest.get('schema') == 4 or 'external_downloads' in manifest:
        raise ValueError('Bundle declares external downloads without external packages')


def download_html(values):
    if not values:
        return ''
    import html
    escape = html.escape
    rows = ''.join(
        f"<li><strong>{escape(value['package'])}</strong>: "
        f"<a href='{escape(value['url'])}' download='{escape(value['download_name'])}'>"
        f"{escape(value['download_name'])}</a> ({value['size']:,} bytes)"
        f"<br>SHA-256: <code>{value['sha256']}</code></li>" for value in values)
    return ('<h2>Additional upstream downloads</h2>'
            '<p>For the packages listed below, download their original archives directly from the upstream publisher. '
            'Copy them alongside the bundle ZIP and installer to the offline machine. Keep the archives intact; '
            'the installer verifies their contents before use.</p><ul>' + rows + '</ul>')
