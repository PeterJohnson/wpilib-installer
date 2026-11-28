"""Install the pinned macOS headless browser used only by acceptance tests."""
import argparse
import json
from pathlib import Path
import platform
import tempfile

from installer_tooling.dashboard_packages import binary_architectures
from installer_tooling.release_archive import extract
from installer_tooling.sdk_packages import verified_archive


def bootstrap(record, target, output, cache, *, archive=None):
    output = Path(output).resolve()
    if output.exists():
        raise ValueError('Browser output must be new')
    source = verified_archive(record, cache, archive=archive)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.test-browser-', dir=output.parent) as temp:
        stage = Path(temp) / 'browser'
        extract(source, stage)
        executable = stage / record['executable']
        system, architectures = binary_architectures(executable)
        if system != 'macos' or target.removeprefix('mac-') not in architectures:
            raise ValueError('Test browser architecture differs from lock')
        if not executable.stat().st_mode & 0o111:
            raise ValueError('Test browser is not executable')
        stage.rename(output)
    return output / record['executable']


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, default=Path('.tools/browser'))
    parser.add_argument('--cache', type=Path, default=Path('build/browser-downloads'))
    parser.add_argument('--github-env', type=Path)
    args = parser.parse_args()
    if platform.system() != 'Darwin' or platform.machine().lower() not in ('x86_64', 'arm64'):
        parser.error('The test browser lock covers native macOS Intel and Apple Silicon')
    target = 'mac-arm64' if platform.machine().lower() == 'arm64' else 'mac-x64'
    lock = json.loads(Path(__file__).with_name('browser-lock.json').read_text())
    executable = bootstrap(lock[target], target, args.output, args.cache)
    if args.github_env:
        with args.github_env.open('a', encoding='utf-8') as output:
            output.write(f'WPILIB_DOCUMENTATION_BROWSER={executable}\n')
    print(executable)


if __name__ == '__main__':
    main()
