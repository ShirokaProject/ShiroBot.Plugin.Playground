"""Container-only runner; the plugin supplies the request through stdin."""
import ctypes
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import codecs
import selectors
import time


def execute(request):
    work = Path('/workspace')
    environment = os.environ.copy()
    environment.update(HOME=str(work), TMPDIR=str(work / '.tmp'), MPLCONFIGDIR=str(work / '.matplotlib'),
                       PYTHONPATH=str(work / '.packages') + os.pathsep + '/permanent/packages')
    for directory in (work / '.tmp', work / '.packages', work / '.local' / 'bin'):
        directory.mkdir(parents=True, exist_ok=True)
    python = request.get('python', sys.executable)
    environment['PATH'] = os.pathsep.join([str(work / '.local' / 'bin'), str(work / 'node_modules' / '.bin'),
                                          str(Path(python).parent), environment['PATH']])
    environment['npm_config_prefix'] = str(work / '.local')
    environment['npm_config_cache'] = str(work / '.npm')
    cwd = work
    if request['action'] == 'install':
        command = [python, '-m', 'pip', 'install', '--no-cache-dir', '--no-input', '--disable-pip-version-check',
                   '--target', str(work / '.packages'), '--', *request['packages']]
    elif request['action'] == 'exec':
        relative = request.get('working_directory') or '.'
        if not isinstance(relative, str) or Path(relative).is_absolute() or '..' in Path(relative).parts:
            raise ValueError('working_directory must be a task-relative directory')
        cwd = (work / relative).resolve(strict=True)
        if not cwd.is_dir() or not cwd.is_relative_to(work):
            raise ValueError('working_directory must stay inside the task')
        command = ['/bin/bash', '--noprofile', '--norc', '-o', 'pipefail', '-c', request['code']]
    elif request['action'] == 'run':
        command = [python, '-u', '-c', request['code']]
    else:
        raise ValueError('Unknown action')
    if request.get('stream'):
        return execute_stream(command, cwd, environment, request.get('timeout', 120), work)
    with tempfile.TemporaryFile(dir=work / '.tmp') as stdout, tempfile.TemporaryFile(dir=work / '.tmp') as stderr:
        process = subprocess.Popen(command, cwd=cwd, env=environment, stdin=subprocess.DEVNULL,
                                   stdout=stdout, stderr=stderr, start_new_session=True)
        timed_out = False
        try:
            process.wait(timeout=request.get('timeout', 120))
        except subprocess.TimeoutExpired:
            timed_out = True
        finally:
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            process.wait()
        stdout.seek(0)
        stderr.seek(0)
        out, err = stdout.read(16001), stderr.read(16001)
        return {'exit_code': process.returncode, 'timed_out': timed_out, 'working_directory': str(cwd.relative_to(work)),
                'stdout': out[:16000].decode(errors='replace'), 'stderr': err[:16000].decode(errors='replace'),
                'output_truncated': len(out) > 16000 or len(err) > 16000}


def execute_stream(command, cwd, environment, timeout, work):
    process = subprocess.Popen(command, cwd=cwd, env=environment, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
    buffers = {'stdout': '', 'stderr': ''}
    decoders = {key: codecs.getincrementaldecoder('utf-8')(errors='replace') for key in buffers}
    timed_out = truncated = False
    deadline = time.monotonic() + timeout
    with selectors.DefaultSelector() as selector:
        selector.register(process.stdout, selectors.EVENT_READ, 'stdout')
        selector.register(process.stderr, selectors.EVENT_READ, 'stderr')
        try:
            while selector.get_map() or process.poll() is None:
                if time.monotonic() >= deadline:
                    timed_out = True
                    break
                if process.poll() is not None:
                    # Reap children holding inherited output pipes after the shell exits.
                    try: os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError: pass
                if not selector.get_map():
                    try: process.wait(timeout=max(0, deadline - time.monotonic()))
                    except subprocess.TimeoutExpired: timed_out = True
                    break
                for key, _ in selector.select(min(0.1, max(0, deadline - time.monotonic()))):
                    chunk = os.read(key.fd, 4096)
                    text = decoders[key.data].decode(chunk, final=not chunk)
                    if text:
                        print(json.dumps({'stream': key.data, 'text': text}), flush=True)
                        buffers[key.data] += text
                        if len(buffers[key.data]) > 16000:
                            buffers[key.data] = buffers[key.data][-16000:]
                            truncated = True
                    if not chunk: selector.unregister(key.fileobj)
        finally:
            try: os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError: pass
            process.wait()
            process.stdout.close()
            process.stderr.close()
    return {'exit_code': process.returncode, 'timed_out': timed_out,
            'working_directory': str(cwd.relative_to(work)), **buffers, 'output_truncated': truncated}


def cancel_runner(token):
    # Match the exact runner argv, never a shell command mentioning the token.
    expected = os.fsencode(__file__) + b'\0' + token.encode() + b'\0'
    for path in Path('/proc').glob('[0-9]*/cmdline'):
        try:
            if path.read_bytes().partition(b'\0')[2] != expected:
                continue
            pid = int(path.parent.name)
            os.kill(pid, signal.SIGUSR1)
            for _ in range(100):
                if not path.exists():
                    break
                time.sleep(0.02)
            else:
                raise RuntimeError('Runner did not stop')
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue


def reap_children():
    # Linux reparents detached grandchildren to this runner, even after setsid().
    pid = os.getpid()
    children = Path(f'/proc/self/task/{pid}/children')
    deadline = time.monotonic() + 3
    while time.monotonic() < deadline:
        while True:
            try:
                if os.waitpid(-1, os.WNOHANG)[0] == 0:
                    break
            except ChildProcessError:
                return
        for child in children.read_text().split():
            try:
                os.kill(int(child), signal.SIGKILL)
            except ProcessLookupError:
                pass
        time.sleep(0.005)
    raise RuntimeError('Command descendants did not exit')


def stop_runner(*_):
    raise SystemExit(130)


if __name__ == '__main__':
    if sys.argv[1:2] == ['--cancel']:
        cancel_runner(sys.argv[2])
        sys.exit(0)
    if ctypes.CDLL(None).prctl(36, 1, 0, 0, 0) != 0:  # PR_SET_CHILD_SUBREAPER
        raise RuntimeError('Cannot isolate command cleanup')
    signal.signal(signal.SIGUSR1, stop_runner)
    try:
        print(json.dumps(execute(json.load(sys.stdin)), ensure_ascii=False))
    except Exception as error:
        print(json.dumps({'error': str(error)}))
        raise SystemExit(1)
    finally:
        signal.signal(signal.SIGUSR1, signal.SIG_IGN)
        reap_children()
