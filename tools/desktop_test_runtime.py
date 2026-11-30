"""Private Linux desktop runtime directories for isolated acceptance sessions."""
from contextlib import contextmanager
from pathlib import Path
import re
import shutil
import tempfile
import time


def mounted_paths(runtime):
    """Read mount identities without traversing a disconnected FUSE filesystem."""
    prefix = str(Path(runtime).resolve())
    mounts = []
    for line in Path('/proc/self/mountinfo').read_text().splitlines():
        # mountinfo escapes whitespace and backslashes using octal sequences.
        path = re.sub(r'\\([0-7]{3})', lambda match: chr(int(match[1], 8)), line.split()[4])
        if path == prefix or path.startswith(prefix + '/'):
            mounts.append(path)
    return mounts


@contextmanager
def private_runtime(prefix, *, cleanup_timeout=30):
    runtime = tempfile.mkdtemp(prefix=prefix)
    try:
        yield runtime
    finally:
        # D-Bus exit precedes document-portal teardown on some desktops. Never
        # recursively delete through its FUSE mount or change portal permissions.
        # On timeout preserve this private directory and fail with its identity.
        deadline = time.monotonic() + cleanup_timeout
        while mounts := mounted_paths(runtime):
            if time.monotonic() >= deadline:
                raise RuntimeError('Desktop services left mounts in the private runtime: '
                                   + ', '.join(mounts))
            time.sleep(0.1)
        shutil.rmtree(runtime)
