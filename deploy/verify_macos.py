"""Exercise the installed Playground Dashboard without sending any chat messages."""
import hashlib
import json
from pathlib import Path
import shutil
import urllib.error
import uuid

from deploy_macos import api, post, root

plugin = 'plugins/ShiroBot.Plugin.Playground'
page = plugin + '/pages/playground'
permanent = Path('/opt/shirobot/python-sandbox/storage/permanent')
name = 'dashboard_verify_' + uuid.uuid4().hex[:12]
filename = name + '.txt'


def submit(element, values):
    value = post(page + '/events', {'event': {'kind': 'submit', 'element': element, 'values': values}})
    assert value['result']['ok'], value['result']
    return value['result'].get('details')


try:
    pages = api(plugin + '/pages')['pages']
    assert any(p['id'] == 'playground' for p in pages)
    rendered = post(page + '/render')
    assert 'main' in json.dumps(rendered) and '1536 MiB' in json.dumps(rendered)
    details = json.loads(submit('run', {'environment': 'main', 'code': "import sys; assert sys.prefix == '/permanent/envs/main'; print(6*7)"}))
    assert details['exit_code'] == 0 and details['stdout'] == '42\n', details
    print('PASS: InstalledDashboardRun (loaded page, original main environment, real Python execution)')
    details = json.loads(submit('shell', {'environment': 'main', 'command': """
set -eu
test "$(python -c 'import sys; print(sys.prefix)')" = /permanent/envs/main
node -e 'process.stdout.write(JSON.stringify({answer:6*7}))' | jq -r .answer
ffmpeg -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=0.1 tone.mp3
test -s tone.mp3
curl -fsS --max-time 30 https://pypi.org/simple/six/ >/dev/null
test "$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 http://169.254.169.254/)" = 403
"""}))
    assert details['exit_code'] == 0 and details['stdout'] == '42\n', details
    print('PASS: InstalledDashboardShell (permanent Python, Node/jq/ffmpeg, public HTTPS, metadata access blocked)')
    submit('create-env', {'environment': name, 'packages': 'six==1.17.0'})
    submit('install-permanent', {'environment': name, 'packages': 'packaging==25.0'})
    content = b'permanent-dashboard-upload\n'
    uploaded = api(page + '/upload?element=permanent-file&name=' + filename, content, 'text/plain')
    assert uploaded['result']['ok'], uploaded['result']
    duplicate = api(page + '/upload?element=permanent-file&name=' + filename, b'overwrite-rejected', 'text/plain')
    assert not duplicate['result']['ok'] and (permanent / 'files' / filename).read_bytes() == content
    code = "import six,packaging; from pathlib import Path; assert six.__version__ == '1.17.0'; assert packaging.__version__ == '25.0'; assert Path('/permanent/files/" + filename + "').read_text() == 'permanent-dashboard-upload\\n'; print('dashboard-ok')"
    details = json.loads(submit('run', {'environment': name, 'code': code}))
    assert details['exit_code'] == 0 and details['stdout'] == 'dashboard-ok\n', details
    cleaned = post(page + '/events', {'event': {'kind': 'click', 'element': 'cleanup'}})
    assert cleaned['result']['ok'], cleaned
    assert (permanent / 'envs' / name).is_dir() and (permanent / 'files' / filename).read_bytes() == content
    print('PASS: InstalledDashboardMaintenance (create/install environment, permanent upload, overwrite rejection, cleanup preserves permanent)')
finally:
    environment = permanent / 'envs' / name
    if environment.is_dir(): shutil.rmtree(environment)
    (permanent / 'files' / filename).unlink(missing_ok=True)

manifest = json.loads((root / 'permanent-before.json').read_text())
after = {str(p.relative_to(permanent)): hashlib.sha256(p.read_bytes()).hexdigest()
         for p in permanent.rglob('*') if p.is_file() and not p.is_symlink()}
assert after == manifest, 'Existing permanent content changed during migration/verification'
print('PASS: MigrationPreservesPermanent (all ' + str(len(manifest)) + ' existing permanent files unchanged)')
state = api('plugins/list')
assert all(next(p for p in state if p['id'] == name)['enable'] for name in ['AiChatPlugin', 'ShiroBot.Plugin.Playground'])
print('PASS: InstalledPlugins (AIChat and Playground enabled)')
