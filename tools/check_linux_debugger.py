"""Exercise a supplied Systemcore debugger against an emulated AArch64 target.

The SDK is mounted read-only at a relocated path with spaces. Only the host test
controller uses Python; the network-isolated Ubuntu runtime contains no Python.
"""
import argparse
import json
import os
from pathlib import Path
import queue
import subprocess
import threading
import time
import uuid

from installer_tooling.common import atomic_json

SDK = '/opt/WPILib SDK/systemcore'
GDB = SDK + '/bin/aarch64-systemcore2027-linux-gnu-gdb'
PROGRAM = '/work/probe'
PROBE = '''struct Counter {
  int value = 3;
  __attribute__((noinline)) void Bump() { ++value; }
};
Counter counter;
int main() {
  counter.Bump();
  return counter.value == 4 ? 0 : 2;
}
'''


class DebuggerCheck:
    def __init__(self, sdk, work, image):
        self.sdk, self.work, self.image = Path(sdk).resolve(), Path(work).resolve(), image
        self.name = 'wpilib-gdb-check-' + uuid.uuid4().hex
        self.processes, self.handles, self.threads = [], [], []
        self.transcript = []
        self.token = 0

    def run(self, args, label, *, check=True):
        path = self.work / (label + '.log')
        with path.open('w') as log:
            result = subprocess.run(['docker', 'exec', self.name, *map(str, args)],
                                    stdout=log, stderr=subprocess.STDOUT, timeout=45)
        output = path.read_text()
        if check and result.returncode:
            raise RuntimeError(f'{label} failed: {output}')
        return result.returncode, output

    def emulator(self, port):
        output = (self.work / f'qemu-{port}.log').open('w')
        self.handles.append(output)
        process = subprocess.Popen(['docker', 'exec', self.name, 'qemu-aarch64',
                                    '-L', SDK + '/aarch64-linux-gnu/sysroot', '-g', str(port), PROGRAM],
                                   stdout=output, stderr=subprocess.STDOUT)
        self.processes.append(process)
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            _, state = self.run(['cat', '/proc/net/tcp'], 'tcp-state')
            if any(line.split()[1].endswith(f':{port:04X}') and line.split()[3] == '0A'
                   for line in state.splitlines()[1:]):
                return process
            if process.poll() is not None:
                raise RuntimeError('QEMU exited before listening')
            time.sleep(0.1)
        raise TimeoutError('QEMU did not listen')

    def check_cli(self):
        qemu = self.emulator(12345)
        commands = ['set pagination off', 'set confirm off', 'target remote 127.0.0.1:12345',
                    'break main', 'continue', 'whatis counter', 'print counter.value',
                    'next', 'print counter.value', 'continue']
        args = [GDB, '--nx', '--nh', '--batch', PROGRAM]
        for command in commands:
            args += ['-ex', command]
        _, output = self.run(args, 'cli-remote')
        if not all(text in output for text in ('$1 = 3', '$2 = 4', 'type = Counter', 'exited normally')):
            raise RuntimeError('CLI debugging did not complete the breakpoint/step/expression checks')
        if qemu.wait(timeout=10) != 0:
            raise RuntimeError('CLI debug target failed')

    def until(self, predicate):
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            try:
                line = self.lines.get(timeout=max(0.01, deadline - time.monotonic()))
            except queue.Empty as error:
                raise TimeoutError('GDB/MI did not reply') from error
            if line is None:
                raise RuntimeError('GDB/MI ended early')
            self.transcript.append(line)
            if predicate(line):
                return line
        raise TimeoutError('GDB/MI did not reply')

    def command(self, text, expected='done'):
        self.token += 1
        self.mi.stdin.write(str(self.token) + text + '\n')
        self.mi.stdin.flush()
        prefix = str(self.token) + '^'
        result = self.until(lambda line: line.startswith(prefix))
        if result[len(prefix):].split(',', 1)[0] != expected:
            raise RuntimeError('GDB/MI command failed: ' + result)
        return result

    def check_mi(self):
        qemu = self.emulator(12346)
        self.mi = subprocess.Popen(['docker', 'exec', '-i', self.name, GDB, '--nx', '--nh',
                                    '--quiet', '--interpreter=mi2'], stdin=subprocess.PIPE,
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, bufsize=1)
        self.processes.append(self.mi)
        self.lines = queue.Queue()

        def reader():
            try:
                for line in self.mi.stdout:
                    self.lines.put(line.rstrip('\n'))
            finally:
                self.lines.put(None)

        thread = threading.Thread(target=reader, daemon=True)
        self.threads.append(thread)
        thread.start()
        self.until(lambda line: line.startswith('(gdb)'))
        self.command('-gdb-set pagination off')
        self.command('-file-exec-and-symbols ' + json.dumps(PROGRAM))
        self.command('-target-select remote 127.0.0.1:12346', expected='connected')
        self.command('-break-insert main')
        self.command('-exec-continue', expected='running')
        self.until(lambda line: line.startswith('*stopped') and 'breakpoint-hit' in line)
        if 'value="3"' not in self.command('-data-evaluate-expression counter.value'):
            raise RuntimeError('GDB/MI initial expression differs')
        self.command('-exec-next', expected='running')
        self.until(lambda line: line.startswith('*stopped') and 'end-stepping-range' in line)
        if 'value="4"' not in self.command('-data-evaluate-expression counter.value'):
            raise RuntimeError('GDB/MI did not step over the method call')
        self.command('-exec-continue', expected='running')
        self.until(lambda line: line.startswith('*stopped') and 'exited-normally' in line)
        self.command('-gdb-exit', expected='exit')
        if self.mi.wait(timeout=10) != 0 or qemu.wait(timeout=10) != 0:
            raise RuntimeError('GDB/MI debug target failed')

    def cleanup(self):
        # Stop the daemon-owned processes before waiting on local docker exec
        # clients. Keep diagnostics even when a protocol assertion fails.
        try:
            subprocess.run(['docker', 'rm', '-f', self.name], stdout=subprocess.DEVNULL,
                           stderr=subprocess.DEVNULL, timeout=30, check=False)
        finally:
            for process in self.processes:
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=10)
            for thread in self.threads:
                thread.join(timeout=10)
            for process in self.processes:
                for stream in (process.stdin, process.stdout, process.stderr):
                    if stream is not None:
                        stream.close()
            for handle in self.handles:
                handle.close()
            (self.work / 'mi-remote.log').write_text('\n'.join(self.transcript) + '\n')

    def check(self):
        if (self.work.exists() or self.work.is_relative_to(self.sdk)
                or not (self.sdk / 'bin' / Path(GDB).name).is_file()):
            raise ValueError('Supply an existing SDK and a fresh, separate acceptance directory')
        self.work.mkdir(parents=True)
        (self.work / 'home').mkdir()
        (self.work / 'probe.cpp').write_text(PROBE)
        try:
            subprocess.run(['docker', 'run', '-d', '--rm', '--pull', 'never', '--name', self.name,
                            '--network', 'none', '--user', f'{os.getuid()}:{os.getgid()}',
                            '-e', 'HOME=/work/home', '-e', 'LC_ALL=C.UTF-8',
                            '-v', f'{self.sdk}:{SDK}:ro', '-v', f'{self.work}:/work', '-w', '/work',
                            self.image, 'sleep', '600'], check=True, stdout=subprocess.DEVNULL, timeout=30)
            status, _ = self.run(['sh', '-c', 'command -v python3'], 'python-executable', check=False)
            _, libraries = self.run(['/sbin/ldconfig', '-p'], 'runtime-libraries')
            if status == 0 or 'libpython' in libraries:
                raise RuntimeError('Acceptance container must not contain Python')
            _, config = self.run([GDB, '--nx', '--nh', '--configuration'], 'configuration')
            if '--without-python' not in config or '--with-expat' not in config:
                raise RuntimeError('Debugger configuration differs')
            _, paths = self.run([GDB, '--nx', '--nh', '--batch', '-ex', 'show sysroot',
                                 '-ex', 'show data-directory'], 'relocation')
            if SDK + '/aarch64-linux-gnu/sysroot' not in paths or SDK + '/share/gdb' not in paths:
                raise RuntimeError('Debugger did not relocate its data and sysroot')
            self.run([SDK + '/bin/aarch64-systemcore2027-linux-gnu-g++', '-g3', '-O0',
                      '-no-pie', '/work/probe.cpp', '-o', PROGRAM], 'compile')
            # The tiny target probe uses a fixed address to simplify QEMU remote
            # debugging. The installed debugger itself remains a PIE executable.
            with (self.work / 'probe').open('rb') as binary:
                header = binary.read(20)
            if header[:4] != b'\x7fELF' or int.from_bytes(header[18:20], 'little') != 183:
                raise RuntimeError('Compiler did not produce an AArch64 ELF')
            print('Checking remote CLI breakpoints, stepping and expressions', flush=True)
            self.check_cli()
            print('Checking the same target through GDB/MI', flush=True)
            self.check_mi()
            report = {'cli_remote': True, 'mi_remote': True, 'relocation': True,
                      'no_host_python': True, 'network': 'docker-network-none', 'target': 'qemu-aarch64'}
            atomic_json(self.work / 'runtime-report.json', report)
            return report
        finally:
            self.cleanup()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--sdk', type=Path, required=True, help='Read-only Systemcore compiler root')
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--image', default='wpilib-gdb-runtime:26.04')
    args = parser.parse_args()
    print(json.dumps(DebuggerCheck(args.sdk, args.work, args.image).check(), indent=2))


if __name__ == '__main__':
    main()
