"""Exercise the image's stdin protocol using the same bounds and mounts as Playground."""
import json
import os
from contextlib import contextmanager
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid

image = sys.argv[1]
protocol = subprocess.check_output(['docker', 'image', 'inspect', '--format',
    '{{ index .Config.Labels "io.shiroka.playground.protocol" }}', image], text=True).strip()
assert protocol == '2', protocol
privileged = sys.platform.startswith('linux') and os.geteuid() == 0
user_uid, user_gid = (65532, 65532) if privileged else (os.getuid(), os.getgid())


@contextmanager
def egress():
    name = 'playground-smoke-' + uuid.uuid4().hex
    network, proxy = name + '-net', name + '-egress'
    try:
        subprocess.run(['docker', 'network', 'create', '--internal', '--opt',
                        'com.docker.network.bridge.gateway_mode_ipv4=isolated', network], check=True, capture_output=True)
        subprocess.run(['docker', 'create', '--name', proxy, '--network', 'bridge', '--cpus', '0.1', '--memory', '64m',
                        '--memory-swap', '64m', '--pids-limit', '32', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges',
                        '--read-only', '--init', '--user', '65534:65534', '--sysctl', 'net.ipv4.ip_forward=0',
                        '--entrypoint', 'python', image, '/sandbox_proxy.py', 'playground-egress'], check=True, capture_output=True)
        subprocess.run(['docker', 'network', 'connect', '--alias', 'playground-egress', network, proxy], check=True, capture_output=True)
        subprocess.run(['docker', 'start', proxy], check=True, capture_output=True)
        subprocess.run(['docker', 'exec', proxy, 'python', '-c', """
import socket,time
for attempt in range(50):
    try:
        socket.create_connection(('playground-egress',3128),timeout=1).close()
        break
    except OSError:
        if attempt == 49: raise
        time.sleep(0.1)
"""], check=True, capture_output=True)
        yield network
    finally:
        subprocess.run(['docker', 'rm', '-f', proxy], capture_output=True)
        subprocess.run(['docker', 'network', 'rm', network], capture_output=True)

with tempfile.TemporaryDirectory(prefix='playground-image-') as temporary, egress() as network:
    root = Path(temporary).resolve()
    work, permanent = root / 'work', root / 'permanent'
    work.mkdir()
    permanent.mkdir()
    (permanent / 'keep.txt').write_text('permanent')
    (work / 'input.csv').write_text('x,y\n1,2\n')
    if privileged:
        # Mirror Playground's host-root layout: only the task and imported input belong to the sandbox user.
        os.chown(work, user_uid, user_gid)
        os.chmod(work, 0o700)
        os.chown(work / 'input.csv', user_uid, user_gid)
        os.chmod(work / 'input.csv', 0o600)
        os.chown(permanent, 0, user_gid)
        os.chmod(permanent, 0o750)
        os.chown(permanent / 'keep.txt', 0, user_gid)
        os.chmod(permanent / 'keep.txt', 0o640)

    def call(request):
        command = ['docker', 'run', '--rm', '-i', '--cpus', '2', '--memory', '1536m', '--memory-swap', '1536m',
            '--pids-limit', '128', '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--read-only', '--init',
            '--user', str(user_uid) + ':' + str(user_gid), '--tmpfs', '/tmp:rw,nosuid,nodev,size=64m',
            '--network', network, '--env', 'HTTP_PROXY=http://playground-egress:3128',
            '--env', 'HTTPS_PROXY=http://playground-egress:3128', '--env', 'http_proxy=http://playground-egress:3128',
            '--env', 'https_proxy=http://playground-egress:3128', '--env', 'NO_PROXY=', '--env', 'no_proxy=',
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
    result = call({'action': 'exec', 'timeout': 60, 'code': """
set -eu
test "$(id -u)" != 0
mkdir -p nested
node -e 'process.stdout.write(JSON.stringify({answer:6*7}))' | jq -r .answer > nested/answer.txt
curl -fsS --max-time 30 https://pypi.org/simple/six/ > nested/public.html
ffmpeg -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=0.1 nested/tone.mp3
git --version
g++ --version | head -n 1
zip -q nested/results.zip output.csv nested/answer.txt
mkdir -p "$HOME/.local/bin"
printf '%s\\n' '#!/bin/sh' 'echo tool-ok' > "$HOME/.local/bin/my-tool"
chmod +x "$HOME/.local/bin/my-tool"
"""})
    assert result['exit_code'] == 0, result
    result = call({'action': 'exec', 'code': "test \"$(cat answer.txt)\" = 42 && test -s tone.mp3 && my-tool", 'working_directory': 'nested', 'timeout': 10})
    assert result['exit_code'] == 0 and result['working_directory'] == 'nested' and result['stdout'] == 'tool-ok\n', result
    result = call({'action': 'exec', 'code': 'false | cat', 'timeout': 10})
    assert result['exit_code'] != 0, result
    print('PASS: ShellToolsAndPersistence (Bash/Node/jq/curl/ffmpeg/git/compiler/zip, workdir, task tools and pipefail)')
    result = call({'action': 'run', 'timeout': 30, 'code': """
import socket, urllib.request, urllib.error
for url in ['http://127.0.0.1/', 'http://10.0.0.1/', 'http://169.254.169.254/',
            'http://host.docker.internal/', 'https://192.168.1.1/', 'http://[::1]/', 'http://1.1.1.1:22/']:
    try: urllib.request.urlopen(url, timeout=3)
    except urllib.error.HTTPError as e: assert e.code == 403, (url, str(e))
    except urllib.error.URLError as e: assert '403' in str(e), (url, str(e))
    else: raise AssertionError('private destination allowed: '+url)
for host in ['1.1.1.1','10.0.0.1','host.docker.internal']:
    try: socket.create_connection((host,443),timeout=2)
    except OSError: pass
    else: raise AssertionError('direct connection allowed: '+host)
print('egress-isolated')
"""})
    assert result['exit_code'] == 0 and result['stdout'] == 'egress-isolated\n', result
    result = call({'action': 'exec', 'code': 'sleep 60 & wait', 'timeout': 1})
    assert result['timed_out'] and result['exit_code'] != 0, result
    print('PASS: ShellTimeoutAndNetworkIsolation (public HTTPS works, proxy blocks private/host/metadata, direct bypass fails, child processes time out)')
