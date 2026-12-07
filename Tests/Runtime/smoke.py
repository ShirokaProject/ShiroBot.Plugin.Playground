"""Exercise the image's stdin protocol using the same bounds and mounts as Playground."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

image = sys.argv[1]
protocol = subprocess.check_output(['docker', 'image', 'inspect', '--format',
    '{{ index .Config.Labels "io.shiroka.playground.protocol" }}', image], text=True).strip()
assert protocol == '1', protocol

with tempfile.TemporaryDirectory(prefix='playground-image-') as temporary:
    root = Path(temporary).resolve()
    work, permanent = root / 'work', root / 'permanent'
    work.mkdir()
    permanent.mkdir()
    (permanent / 'keep.txt').write_text('permanent')
    (work / 'input.csv').write_text('x,y\n1,2\n')

    def call(request):
        command = ['docker', 'run', '--rm', '-i', '--cpus', '2', '--memory', '1536m', '--memory-swap', '1536m',
            '--pids-limit', '128', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--read-only', '--init',
            '--user', str(os.getuid()) + ':' + str(os.getgid()), '--tmpfs', '/tmp:rw,nosuid,nodev,size=64m',
            '--mount', 'type=bind,source=' + str(work) + ',target=/workspace',
            '--mount', 'type=bind,source=' + str(permanent) + ',target=/permanent,readonly', image]
        process = subprocess.run(command, input=json.dumps(request), capture_output=True, text=True, timeout=90)
        assert process.returncode == 0, process.stdout + process.stderr
        return json.loads(process.stdout)

    result = call({'action': 'run', 'timeout': 20, 'code': """
from pathlib import Path
import errno, sys, wave
assert sys.version_info[:2] == (3,12)
assert Path('/sys/fs/cgroup/memory.max').read_text().strip() == str(1536*1024*1024)
assert Path('/sys/fs/cgroup/memory.swap.max').read_text().strip() == '0'
quota, period = map(int, Path('/sys/fs/cgroup/cpu.max').read_text().split())
assert quota / period == 2
assert Path('/sys/fs/cgroup/pids.max').read_text().strip() == '128'
assert not Path('/var/run/docker.sock').exists()
assert Path('input.csv').read_text() == 'x,y\\n1,2\\n'
assert Path('/permanent/keep.txt').read_text() == 'permanent'
for path in ['/cannot-write', '/permanent/keep.txt']:
    try: Path(path).write_text('overwrite')
    except OSError as e: assert e.errno in (errno.EROFS, errno.EACCES)
    else: raise AssertionError('protected path is writable')
Path('output.csv').write_text('sum\\n3\\n')
with wave.open('tone.wav', 'wb') as sound:
    sound.setnchannels(1); sound.setsampwidth(2); sound.setframerate(16000); sound.writeframes(b'\\x00\\x00'*160)
print('runtime-ok')
"""})
    assert result['exit_code'] == 0 and result['stdout'] == 'runtime-ok\n', result
    assert (work / 'output.csv').read_text() == 'sum\n3\n'
    assert (work / 'tone.wav').read_bytes()[:4] == b'RIFF'
    assert (permanent / 'keep.txt').read_text() == 'permanent'
    print('PASS: RuntimeProtocolAndLimits (Python 3.12, files/audio, bounded container, read-only permanent)')
    result = call({'action': 'install', 'packages': ['six==1.17.0'], 'timeout': 60})
    assert result['exit_code'] == 0, result
    result = call({'action': 'run', 'code': "import six; assert six.__version__ == '1.17.0'; print(six.__file__)", 'timeout': 10})
    assert result['exit_code'] == 0 and '/workspace/.packages/' in result['stdout'], result
    print('PASS: TemporaryPip (install and import across separate containers)')
    result = call({'action': 'run', 'code': "import time; time.sleep(60)", 'timeout': 1})
    assert result['timed_out'] and result['exit_code'] != 0, result
    result = call({'action': 'run', 'code': "print('x'*20000)", 'timeout': 10})
    assert result['output_truncated'] and len(result['stdout']) == 16000, result
    print('PASS: TimeoutAndOutputBounds (terminate script and truncate large output)')
