"""Observe namespace and seccomp boundaries of an owned Chromium process tree."""
from pathlib import Path


def linux_renderer_sandbox(parent, proc=Path('/proc')):
    records = {}
    for path in proc.iterdir():
        if not path.name.isdigit():
            continue
        try:
            status = dict(line.split(':', 1) for line in (path / 'status').read_text().splitlines())
            records[int(path.name)] = (int(status['PPid']), status, (path / 'cmdline').read_bytes())
        except (OSError, ValueError, KeyError):
            continue  # Short-lived helpers may exit while /proc is being read.
    descendants = {parent}
    while True:
        found = {pid for pid, (ppid, _, _) in records.items() if ppid in descendants}
        if found <= descendants:
            break
        descendants.update(found)
    renderers = []
    for pid in sorted(descendants - {parent}):
        _, status, arguments = records[pid]
        # Chromium rewrites /proc/cmdline as one space-separated process title
        # after forking from the zygote; it is no longer always NUL-delimited argv.
        tokens = arguments.replace(b'\0', b' ').split()
        if b'--type=renderer' not in tokens:
            continue
        evidence = {'pid': pid, 'no_new_privileges': status.get('NoNewPrivs', '').strip(),
                    'seccomp': status.get('Seccomp', '').strip(), 'namespace_pids': status.get('NSpid', '').split()}
        if (b'--no-sandbox' in tokens or evidence['no_new_privileges'] != '1'
                or evidence['seccomp'] != '2' or len(evidence['namespace_pids']) < 2):
            raise ValueError(f'Application renderer is not isolated by namespaces and seccomp: {evidence}')
        renderers.append(evidence)
    if not renderers:
        raise ValueError('No sandboxed application renderer was observed')
    return renderers

