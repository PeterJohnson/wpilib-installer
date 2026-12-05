"""Time an acceptance script without recording arguments, keys or payloads.

SLH operation and subprocess totals cover this Python process only. Child Python
processes are included in subprocess/total wall time, not the SLH counters. The
aggregate counters can overlap (for example a subprocess called by a wrapper).
"""

import argparse
from contextlib import ExitStack
from functools import wraps
import json
from pathlib import Path
import platform
import runpy
import subprocess
import sys
from time import perf_counter
from unittest.mock import patch

from installer_tooling import root_signing


def profile(script, arguments, report):
    counters = {}

    def timed(name, function):
        @wraps(function)
        def call(*args, **kwargs):
            started = perf_counter()
            try:
                return function(*args, **kwargs)
            finally:
                item = counters.setdefault(name, {'calls': 0, 'seconds': 0.0})
                item['calls'] += 1
                item['seconds'] += perf_counter() - started
        return call

    started = perf_counter()
    status = 'failed'
    old_argv, old_path = sys.argv, sys.path[:]
    try:
        sys.argv = [str(script), *arguments]
        sys.path.insert(0, str(Path(script).resolve().parent))
        with ExitStack() as stack:
            for owner, attribute, name in (
                (root_signing, 'generate_private_pem', 'slh_key_generation'),
                (root_signing.RootSigner, 'sign', 'slh_signing'),
                (root_signing.RootKey, 'verify_signature', 'slh_verification'),
                (subprocess, 'run', 'subprocess_wall'),
            ):
                stack.enter_context(patch.object(owner, attribute, timed(name, getattr(owner, attribute))))
            try:
                runpy.run_path(str(script), run_name='__main__')
            except SystemExit as exc:
                if exc.code is None or exc.code == 0:
                    status = 'passed'
                raise
            else:
                status = 'passed'
    finally:
        sys.argv, sys.path[:] = old_argv, old_path
        report = Path(report)
        report.parent.mkdir(parents=True, exist_ok=True)
        report.write_text(json.dumps({
            'schema': 1, 'script': Path(script).name, 'status': status,
            'host_machine': platform.machine(), 'wall_seconds': perf_counter() - started,
            'scope': 'Counters cover this Python process only; subprocess wall time includes children.',
            'counters': counters,
        }, indent=2) + '\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--report', type=Path, required=True)
    parser.add_argument('script', type=Path)
    parser.add_argument('arguments', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    profile(args.script, args.arguments, args.report)
