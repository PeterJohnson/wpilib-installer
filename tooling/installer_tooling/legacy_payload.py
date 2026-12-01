"""Extract an exact inventory of regular payload files from a verified inner archive."""
import tarfile
import zipfile
from .payload import inventory


def select_legacy_files(inner, definition, output):
    """Never mount or execute the old installer; copy exact regular members only."""
    selected = definition['legacy_files']
    seen = set()
    output.mkdir()

    def copy(name, size, stream):
        if name in seen or size != selected[name]['size']:
            raise ValueError('Duplicate or resized Selected legacy member')
        seen.add(name)
        destination = output / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        with destination.open('xb') as target:
            remaining = size
            while data := stream.read(min(1024 * 1024, remaining + 1)):
                remaining -= len(data)
                if remaining < 0:
                    raise ValueError('Selected legacy member exceeds its locked size')
                target.write(data)
            if remaining:
                raise ValueError('Truncated Selected legacy member')
        destination.chmod(0o644)

    if definition['artifacts_member'].endswith('.zip'):
        with zipfile.ZipFile(inner) as archive:
            for member in archive.infolist():
                if member.filename not in selected:
                    continue
                if member.is_dir() or ((member.external_attr >> 16) & 0o170000) not in (0, 0o100000):
                    raise ValueError('Selected legacy ZIP member must be a regular file')
                with archive.open(member) as stream:
                    copy(member.filename, member.file_size, stream)
    else:
        with tarfile.open(inner, 'r|gz') as archive:
            for member in archive:
                if member.name not in selected:
                    continue
                if not member.isfile():
                    raise ValueError('Selected legacy tar member must be a regular file')
                with archive.extractfile(member) as stream:
                    copy(member.name, member.size, stream)
    if seen != set(selected) or inventory(output) != selected:
        raise ValueError('Selected Selected legacy contents differ from the lock')

