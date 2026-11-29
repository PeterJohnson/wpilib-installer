"""Compare public-launcher offline preview latency using the same signed bundle.

Runs one warmup per application, then alternates application order. Does not
install packages. Reports end-to-end wall time and any native TIMING phases.
"""
import argparse
import hashlib
import json
from pathlib import Path
import statistics
import tempfile
import time

if __package__:
    from .native_process import run_bounded
else:
    from native_process import run_bounded


def benchmark(applications, bundle, packages, assets, runs):
    results = {name: [] for name in applications}
    plan_id = None
    with tempfile.TemporaryDirectory(prefix='wpilib-preview-benchmark-') as tmp:
        root = Path(tmp) / 'installation'
        for iteration in range(runs + 1):
            order = list(applications.items())
            if iteration % 2:
                order.reverse()
            for name, app in order:
                command = [app, '--command', 'plan', '--operation', 'install',
                           '--root', root, '--bundle', bundle]
                for package in packages:
                    command += ['--package', package]
                for asset in assets:
                    command += ['--asset', asset]
                started = time.perf_counter()
                response = run_bounded(command, timeout=900)
                elapsed = (time.perf_counter() - started) * 1000
                if response.returncode:
                    raise ValueError(f'{name}: preview failed: {response.stdout}\n{response.stderr}')
                plan = json.loads(response.stdout)
                if plan.get('status') != 'ok' or root.exists():
                    raise ValueError(f'{name}: preview failed or created an installation')
                plan_id = plan_id or plan['plan_id']
                if plan['plan_id'] != plan_id:
                    raise ValueError('Applications produced different package plans')
                phases = [json.loads(line.removeprefix('TIMING '))
                          for line in response.stderr.splitlines() if line.startswith('TIMING ')]
                if iteration:
                    results[name].append({'wall_ms': round(elapsed, 2), 'phases': phases})
    identities = {}
    for name, app in applications.items():
        with app.open('rb') as stream:
            identities[name] = {'path': str(app), 'sha256': hashlib.file_digest(stream, 'sha256').hexdigest()}
    return {'schema': 1, 'scope': 'Local offline plan; one warmup, no installation or cold-cache claim',
            'bundle': str(bundle), 'bundle_bytes': bundle.stat().st_size, 'applications': identities,
            'runs': results, 'median_ms': {name: round(statistics.median(r['wall_ms'] for r in rows), 2)
                                         for name, rows in results.items()}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', action='append', required=True, metavar='LABEL=PATH')
    parser.add_argument('--bundle', type=Path, required=True)
    parser.add_argument('--package', action='append', required=True)
    parser.add_argument('--asset', action='append', type=Path, default=[])
    parser.add_argument('--runs', type=int, default=3)
    parser.add_argument('--report', type=Path, required=True)
    args = parser.parse_args()
    applications = {}
    for value in args.app:
        label, separator, path = value.partition('=')
        if not separator or not label or label in applications:
            parser.error('--app requires a unique LABEL=PATH')
        applications[label] = Path(path).resolve()
    if args.runs < 1:
        parser.error('--runs must be positive')
    report = benchmark(applications, args.bundle.resolve(), args.package,
                       [p.resolve() for p in args.asset], args.runs)
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(report['median_ms'], indent=2))


if __name__ == '__main__':
    main()
