"""Observe namespace and seccomp boundaries of an owned Chromium process tree."""
from pathlib import Path


def process_tree(parent, proc=Path('/proc')):
    records = {}
    for path in proc.iterdir():
        if not path.name.isdigit():
            continue
        try:
            status = dict(line.split(':', 1) for line in (path / 'status').read_text().splitlines())
            record = {'parent': int(status['PPid']), 'status': status}
        except (OSError, ValueError, KeyError):
            continue  # Short-lived helpers may exit while /proc is being read.
        try:
            record['arguments'] = (path / 'cmdline').read_bytes().replace(b'\0', b' ').decode(errors='replace')
        except OSError as error:
            record['arguments'] = ''
            record['command_error'] = str(error)
        records[int(path.name)] = record
    descendants = {parent}
    while True:
        found = {pid for pid, record in records.items() if record['parent'] in descendants}
        if found <= descendants:
            break
        descendants.update(found)
    return {pid: records[pid] for pid in sorted(descendants) if pid in records}


def linux_renderer_sandbox(parent, proc=Path('/proc')):
    renderers = []
    for pid, record in process_tree(parent, proc).items():
        if pid == parent:
            continue
        status, arguments = record['status'], record['arguments']
        # Chromium rewrites /proc/cmdline as one space-separated process title
        # after forking from the zygote; it is no longer always NUL-delimited argv.
        tokens = arguments.split()
        if '--type=renderer' not in tokens:
            continue
        evidence = {'pid': pid, 'no_new_privileges': status.get('NoNewPrivs', '').strip(),
                    'seccomp': status.get('Seccomp', '').strip(), 'namespace_pids': status.get('NSpid', '').split()}
        if ('--no-sandbox' in tokens or evidence['no_new_privileges'] != '1'
                or evidence['seccomp'] != '2' or len(evidence['namespace_pids']) < 2):
            raise ValueError(f'Application renderer is not isolated by namespaces and seccomp: {evidence}')
        renderers.append(evidence)
    if not renderers:
        raise ValueError('No sandboxed application renderer was observed')
    return renderers


if __name__ == '__main__':
    import argparse
    import json
    import sys

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--parent', type=int, required=True)
    args = parser.parse_args()
    try:
        renderers = linux_renderer_sandbox(args.parent)
        print(json.dumps({'renderers': renderers}))
    except ValueError as error:
        print(json.dumps({'error': str(error), 'processes': process_tree(args.parent)}))
        sys.exit(1)

