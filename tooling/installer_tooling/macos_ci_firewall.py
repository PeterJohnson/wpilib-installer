"""Offline Electron acceptance without nesting macOS Seatbelt sandboxes.

PF filters sockets by the test child's effective group. The logged-in user stays
the same for WindowServer, while the CI agent keeps its ordinary group/network.
Only a private anchor is changed; the system ruleset and PF states are preserved.
"""
from contextlib import contextmanager
import os
import re
import subprocess
import sys
import uuid


def pfctl(*arguments, input=None):
    return subprocess.run(['sudo', '-n', '/sbin/pfctl', *arguments], input=input,
                          text=True, capture_output=True, check=True, timeout=30)


@contextmanager
def macos_ci_firewall():
    """Yield a command prefix; always remove our anchor and PF enable reference."""
    if sys.platform != 'darwin' or os.environ.get('GITHUB_ACTIONS') != 'true':
        raise ValueError('Group-scoped firewall is restricted to macOS GitHub CI')
    import grp
    group = grp.getgrnam('daemon').gr_gid
    if group == os.getegid() or os.geteuid() == 0:
        raise ValueError('Offline child must have a distinct group and a non-root user')
    # macOS supplies this wildcard anchor in its active system ruleset. Refuse
    # to replace a customized ruleset if the expected attachment is absent.
    if not re.search(r'^anchor "com\.apple/\*"', pfctl('-sr').stdout, re.MULTILINE):
        raise ValueError('The active PF ruleset lacks the Apple wildcard anchor')
    anchor = 'com.apple/wpilib-offline-' + uuid.uuid4().hex
    # Leave loopback out of the rules entirely. Creating PF state for local
    # traffic can interfere with the packet's second traversal on macOS.
    rules = ''.join(
        f'block return out quick on ! lo0 {family} proto {{ tcp udp }} '
        f'from any to ! {loopback} user {os.geteuid()} group {group}\n'
        for family, loopback in (('inet', '127.0.0.0/8'), ('inet6', '::1')))
    token = None
    try:
        pfctl('-a', anchor, '-f', '-', input=rules)
        enabled = pfctl('-E')
        match = re.search(r'Token\s*:\s*(\d+)', enabled.stdout + enabled.stderr)
        if not match:
            raise ValueError('PF did not return an enable reference token')
        token = match.group(1)
        print('Offline PF anchor active for test group: ' + anchor, flush=True)
        # Hosted runners grant passwordless sudo to root, not arbitrary run-as
        # groups. Drop all root credentials before executing any test command.
        drop = ('import os, sys; '
                f'os.setgroups([{group}]); os.setgid({group}); os.setuid({os.geteuid()}); '
                'os.execvpe(sys.argv[1], sys.argv[1:], os.environ)')
        yield ['sudo', '-n', '-E', sys.executable, '-c', drop]
    finally:
        try:
            pfctl('-a', anchor, '-F', 'rules')
        finally:
            if token is not None:
                pfctl('-X', token)

