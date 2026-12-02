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
    return linux_sandboxed_children(parent, proc)


def linux_sandboxed_children(parent, proc=Path('/proc'), *, include_forked=False):
    children = []
    tree = process_tree(parent, proc)
    for pid, record in tree.items():
        if pid == parent:
            continue
        status, arguments = record['status'], record['arguments']
        # Chromium rewrites /proc/cmdline as one space-separated process title
        # after forking from the zygote; it is no longer always NUL-delimited argv.
        tokens = arguments.split()
        renderer = '--type=renderer' in tokens
        forked = False
        if not renderer and include_forked and '--type=zygote' in tokens:
            # Some Electron versions leave a forked child's original zygote
            # argv intact. Identify an isolated descendant separately; do not
            # claim a renderer role from that inherited command line.
            ancestor = tree.get(record['parent'], {})
            forked = ('--type=zygote' in ancestor.get('arguments', '').split()
                      and '--no-zygote-sandbox' not in tokens
                      and len(ancestor.get('status', {}).get('NSpid', '').split()) >= 2
                      and int(status.get('Threads', '0')) > 1
                      and status.get('Seccomp', '').strip() == '2')
        if not renderer and not forked:
            continue
        evidence = {'pid': pid, 'no_new_privileges': status.get('NoNewPrivs', '').strip(),
                    'seccomp': status.get('Seccomp', '').strip(), 'namespace_pids': status.get('NSpid', '').split(),
                    'identity': 'renderer-command-line' if renderer else 'sandboxed-zygote-descendant'}
        if ('--no-sandbox' in tokens or evidence['no_new_privileges'] != '1'
                or evidence['seccomp'] != '2' or len(evidence['namespace_pids']) < 2):
            raise ValueError(f'Application renderer is not isolated by namespaces and seccomp: {evidence}')
        children.append(evidence)
    if not children:
        raise ValueError('No sandboxed application renderer was observed')
    return children


if __name__ == '__main__':
    import argparse
    import json
    import sys

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--parent', type=int, required=True)
    parser.add_argument('--include-forked', action='store_true')
    args = parser.parse_args()
    try:
        children = linux_sandboxed_children(args.parent, include_forked=args.include_forked)
        print(json.dumps({'sandboxed_processes': children}))
    except ValueError as error:
        print(json.dumps({'error': str(error), 'processes': process_tree(args.parent)}))
        sys.exit(1)

