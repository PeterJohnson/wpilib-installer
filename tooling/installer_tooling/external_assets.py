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


def acquire(source, record, cache, *, online=False):
    validate_file(record)
    if online:
        return cached_file('', source['download_name'], record, cache,
                           url=source['url'], opener=open_direct)
    # Cache replay is explicit and does not invoke an opener, including on a
    # missing or corrupt entry. The client will add locally supplied sidecars.
    path = Path(cache) / record['sha256']
    if not path.is_file() or path.stat().st_size != record['size'] or digest(path) != record['sha256']:
        raise ValueError('External archives require explicit upstream or offline sidecar acquisition')
    return path


def stage(descriptor, expected, policy, destination):
    if not isinstance(descriptor, dict) or set(descriptor) != {'url', 'download_name', 'prefix', 'size', 'sha256'}:
        raise ValueError('External archive requires URL, download name, prefix, size and sha256')
    source = {key: descriptor[key] for key in ('url', 'download_name')}
    validate_source(source, policy)
    record = {key: descriptor[key] for key in ('size', 'sha256')}
    validate_file(record)
    # No extracted producer payload or downloaded archive is needed in release.tar.
    # All input bytes stay in this private verification workspace.
    with tempfile.TemporaryDirectory(prefix='ifw-external-input-') as tmp:
        root = Path(tmp)
        cached = cached_file('', source['download_name'], record, root / 'cache',
                             url=source['url'], opener=open_direct)
        local = root / source['download_name']
        shutil.copyfile(cached, local)
        from .data_archives import stage as stage_data
        archive = stage_data({'path': local.name, 'prefix': descriptor['prefix'], **record}, root,
                             expected, destination)
    return archive
