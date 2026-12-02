"""Capture the exact tracked source bytes used by a clean native build."""
import hashlib
import io
from pathlib import Path
import subprocess
import tarfile
import tempfile

if __package__:
    from .client_provenance import canonical, source_identity
else:
    from client_provenance import canonical, source_identity


def verify(archive, expected):
    records = {}
    with tarfile.open(archive) as source:
        for member in source:
            if member.isdir():
                continue
            if (member.name in records or member.name.startswith('/') or '\\' in member.name
                    or any(part in ('', '.', '..') for part in member.name.split('/'))):
                raise ValueError('Invalid manager source entry')
            if member.issym():
                records[member.name] = {'link': member.linkname}
            elif member.isfile():
                records[member.name] = {'sha256': hashlib.file_digest(source.extractfile(member), 'sha256').hexdigest()}
            else:
                raise ValueError('Unsupported manager source entry')
    if hashlib.sha256(canonical(records)).hexdigest() != expected:
        raise ValueError('Source archive differs from the build source tree')


def capture(repo, output, identity):
    repo, output = Path(repo), Path(output)
    if identity.get('modified') is not False or source_identity(repo) != identity:
        raise ValueError('Source archive requires the unchanged clean build tree')
    output.parent.mkdir(parents=True, exist_ok=True)
    index = subprocess.check_output(['git', '-C', str(repo), 'ls-files', '--stage', '-z'])
    with tempfile.TemporaryDirectory(prefix='.source-tree-', dir=output.parent) as temporary:
        staged = Path(temporary) / 'manager-source.tar'
        with tarfile.open(staged, 'w') as archive:
            for raw in index.split(b'\0'):
                if not raw:
                    continue
                metadata, raw_name = raw.split(b'\t', 1)
                mode, _, stage = metadata.decode().split()
                if stage != '0' or mode not in ('100644', '100755', '120000'):
                    raise ValueError('Unsupported tracked source entry')
                name = raw_name.decode('utf-8')
                path = repo / name
                member = tarfile.TarInfo(name)
                member.mode = 0o755 if mode == '100755' else 0o644
                if path.is_symlink():
                    member.type = tarfile.SYMTYPE
                    member.linkname = str(path.readlink())
                    archive.addfile(member)
                else:
                    # Preserve checkout transformations such as CRLF exactly.
                    # Git archive alone returns repository blob bytes instead.
                    data = path.read_bytes()
                    member.size = len(data)
                    archive.addfile(member, io.BytesIO(data))
        verify(staged, identity['tracked_tree_sha256'])
        if source_identity(repo) != identity:
            raise ValueError('Source changed during archive capture')
        staged.replace(output)
