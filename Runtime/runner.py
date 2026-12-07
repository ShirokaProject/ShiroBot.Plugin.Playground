"""Container-only runner; the plugin supplies the request through stdin."""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile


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


if __name__ == '__main__':
    try:
        print(json.dumps(execute(json.load(sys.stdin)), ensure_ascii=False))
    except Exception as error:
        print(json.dumps({'error': str(error)}))
        raise SystemExit(1)
