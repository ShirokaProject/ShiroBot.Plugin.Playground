"""Switch an installed Playground to a pinned GHCR runtime, preserving storage and config."""
import datetime
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tomllib

from deploy_macos import api, install, post, root, write

image, expected_dll = sys.argv[1:3]
assert re.fullmatch(r'ghcr\.io/shirokaproject/playground-python@sha256:[a-f0-9]{64}', image), 'Expected an exact Playground GHCR digest'
plugin = Path('/opt/shirobot/plugins/ShiroBot.Plugin.Playground')
dll = plugin / 'ShiroBot.Plugin.Playground.dll'
config_path = plugin / 'config.toml'
original = config_path.read_bytes()
config = tomllib.loads(original.decode('utf-8-sig'))
permanent = Path(config['storage_path']) / 'permanent'


def files():
    return {str(p.relative_to(permanent)): hashlib.sha256(p.read_bytes()).hexdigest()
        for p in permanent.rglob('*') if p.is_file() and not p.is_symlink()}


before = files()
assert hashlib.sha256((root / dll.name).read_bytes()).hexdigest() == expected_dll
subprocess.run(['/usr/local/bin/docker', 'pull', image], check=True)
protocol = subprocess.check_output(['/usr/local/bin/docker', 'image', 'inspect', '--format',
    '{{ index .Config.Labels "io.shiroka.playground.protocol" }}', image], text=True).strip()
assert protocol == '2'
text, count = re.subn(r'(?m)^sandbox_image\s*=.*$', 'sandbox_image = ' + json.dumps(image), original.decode('utf-8-sig'))
assert count == 1
updated = tomllib.loads(text)
assert updated == {**config, 'sandbox_image': image}, 'Unrelated settings changed'
backup = Path('/opt/shirobot') / ('backup-' + datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '-playground-ghcr')
backup.mkdir(mode=0o700)
for path in [dll, config_path]: shutil.copy2(path, backup / path.name)
post('plugins/ShiroBot.Plugin.Playground/disable')
try:
    assert config_path.read_bytes() == original, 'Configuration changed concurrently'
    write(config_path, text.encode())
    install(dll.name, expected_dll)
    details = json.loads(post('plugins/ShiroBot.Plugin.Playground/actions/status')['details'])
    assert details['sandbox_image'] == image and details['cpu_cores'] == 2 and details['memory_mib'] == 1536 and details['storage_gib'] == 20
    result = post('plugins/ShiroBot.Plugin.Playground/pages/playground/events', {'event': {
        'kind': 'submit', 'element': 'run', 'values': {'environment': 'main',
        'code': "import sys; assert sys.prefix == '/permanent/envs/main'; print('ghcr-runtime-ok')"}}})['result']
    execution = json.loads(result['details']) if result['ok'] else result
    assert execution.get('exit_code') == 0 and execution['stdout'] == 'ghcr-runtime-ok\n', execution
    result = post('plugins/ShiroBot.Plugin.Playground/pages/playground/events', {'event': {
        'kind': 'submit', 'element': 'shell', 'values': {'environment': 'main',
        'command': "test \"$(python -c 'import sys; print(sys.prefix)')\" = /permanent/envs/main && node -e 'console.log(6*7)'"}}})['result']
    execution = json.loads(result['details']) if result['ok'] else result
    assert execution.get('exit_code') == 0 and execution['stdout'] == '42\n', execution
    assert files() == before, 'Permanent content changed'
    assert hashlib.sha256(dll.read_bytes()).hexdigest() == expected_dll
except Exception:
    post('plugins/ShiroBot.Plugin.Playground/disable')
    write(config_path, original)
    write(dll.with_name(dll.name + '.disable'), (backup / dll.name).read_bytes())
    post('plugins/ShiroBot.Plugin.Playground/enable')
    raise
print(json.dumps({'backup': str(backup), 'image': image, 'plugin_sha256': expected_dll,
    'permanent_files_unchanged': len(before), 'dashboard_run': 'passed'}, ensure_ascii=False))
