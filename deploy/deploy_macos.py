"""Migrate the existing Python MCP installation to the Playground plugin in place."""
import copy
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tomllib
import urllib.request

root = Path(__file__).resolve().parent
bot = Path('/opt/shirobot')
legacy = bot / 'python-sandbox'
chat = bot / 'plugins/AiChatPlugin'
playground = bot / 'plugins/ShiroBot.Plugin.Playground'
host = tomllib.loads((bot / 'config.toml').read_text(encoding='utf-8-sig'))['api']
base = host['listen_urls'][0].replace('0.0.0.0', '127.0.0.1').replace('*', '127.0.0.1') + '/api/v1/'


def api(path, body=None, content_type='application/json'):
    request = urllib.request.Request(base + path, data=body,
        headers={'Authorization': 'Bearer ' + host['token'], 'Content-Type': content_type})
    with urllib.request.urlopen(request, timeout=360) as response:
        return json.load(response)


def post(path, body=None):
    return api(path, json.dumps(body or {}).encode())


def install(name, expected):
    content = (root / name).read_bytes()
    assert hashlib.sha256(content).hexdigest() == expected, 'Incoming checksum mismatch: ' + name
    boundary = 'PlaygroundUpload' + os.urandom(16).hex()
    body = ('--' + boundary + '\r\nContent-Disposition: form-data; name="file"; filename="' + name +
            '"\r\nContent-Type: application/octet-stream\r\n\r\n').encode() + content + ('\r\n--' + boundary + '--\r\n').encode()
    upload = api('plugins/upload', body, 'multipart/form-data; boundary=' + boundary)
    result = post('plugins/upload/' + upload['upload_id'] + '/confirm', {'replace': True, 'enable': True})
    assert result.get('success') and not result.get('pending_restart'), result
    return result


def toml(value):
    if isinstance(value, bool): return 'true' if value else 'false'
    if isinstance(value, dict): return '{ ' + ', '.join(json.dumps(k) + ' = ' + toml(v) for k, v in value.items()) + ' }'
    if isinstance(value, list): return '[' + ', '.join(toml(v) for v in value) + ']'
    return json.dumps(value, ensure_ascii=False)


def replace_section(text, name, values):
    section = re.search(r'(?ms)^\[' + re.escape(name) + r'\][ \t]*\n(.*?)(?=^\[|\Z)', text)
    assert section, 'Missing config section: ' + name
    return text[:section.start(1)] + '\n'.join(k + ' = ' + toml(v) for k, v in values.items()) + '\n\n' + text[section.end(1):]


def write(path, data):
    temp = path.with_name(path.name + '.playground-new')
    with temp.open('xb') as stream:
        temp.chmod(0o600)
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    temp.replace(path)


if __name__ == '__main__':
    chat_hash, playground_hash = sys.argv[1:3]
    original = (chat / 'config.toml').read_bytes()
    config = tomllib.loads(original.decode('utf-8-sig'))
    updated = copy.deepcopy(config)
    updated['tool_use']['plugin_tools']['enabled'] = True
    updated['tool_use']['plugin_tools']['allow_proactive'] = False
    for server in updated['tool_use']['mcp']['servers']:
        if server['name'] == 'python': server['enabled'] = False
    text = replace_section(original.decode('utf-8-sig'), 'tool_use.plugin_tools', updated['tool_use']['plugin_tools'])
    text = replace_section(text, 'tool_use.mcp', updated['tool_use']['mcp'])
    assert tomllib.loads(text) == updated, 'Unrelated AIChat settings changed'
    sandbox = json.loads((legacy / 'config.json').read_text())
    assert sandbox['storage_bytes'] == 20 * 1024 ** 3
    assert Path(sandbox['storage']).is_mount(), 'Existing sandbox volume is not mounted'
    backup = bot / ('backup-' + datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '-playground')
    backup.mkdir(mode=0o700)
    for name in ['ShiroBot.AiChatPlugin.dll', 'config.toml']:
        shutil.copy2(chat / name, backup / name)
    shutil.copytree(sandbox['state'], backup / 'state')
    agent = Path('/Users/greepar/Library/LaunchAgents/uk.greepar.shiro-python-sandbox.plist')
    shutil.copy2(agent, backup / agent.name)
    if playground.exists():
        assert not list(playground.glob('*.dll*')), 'Playground already installed; inspect before redeploying'
    playground.mkdir(exist_ok=True)
    settings = {'enabled': True, 'allow_everyone': False, 'cpu_cores': 2, 'memory_mib': 1536, 'storage_gib': 20,
        'storage_path': sandbox['storage'], 'disk_image_path': sandbox['disk_image'], 'state_path': sandbox['state'],
        'retention_hours': 24, 'timeout_seconds': 240}
    write(playground / 'config.toml', ('\n'.join(k + ' = ' + toml(v) for k, v in settings.items()) + '\n').encode())
    post('plugins/AiChatPlugin/disable')
    try:
        assert (chat / 'config.toml').read_bytes() == original, 'AIChat configuration changed concurrently'
        write(chat / 'config.toml', text.encode())
        # Stop legacy cleanup before Playground starts using the same task directories.
        subprocess.run(['/bin/launchctl', 'bootout', 'gui/501', str(agent)], check=True)
        subprocess.run(['/usr/local/bin/docker', 'stop', sandbox['container']], check=True, capture_output=True)
        install('ShiroBot.Plugin.Playground.dll', playground_hash)
        state = api('plugins/ShiroBot.Plugin.Playground/config')['config']
        assert state['storage_path'] == sandbox['storage'] and state['state_path'] == sandbox['state'], state
        assert state['cpu_cores'] == 2 and state['memory_mib'] == 1536 and state['storage_gib'] == 20, state
        install('ShiroBot.AiChatPlugin.dll', chat_hash)
        active = api('plugins/AiChatPlugin/config')['config']['tool_use']
        assert active['plugin_tools']['enabled'] and not next(s for s in active['mcp']['servers'] if s['name'] == 'python')['enabled']
        # Keep the launch agent as a backup, outside LaunchAgents, so it stays retired after login.
        agent.rename(backup / (agent.name + '.retired'))
    except Exception:
        try: post('plugins/ShiroBot.Plugin.Playground/disable')
        except Exception: pass
        write(chat / 'config.toml', original)
        target = chat / 'ShiroBot.AiChatPlugin.dll.disable'
        if not target.exists():
            post('plugins/AiChatPlugin/disable')
        write(target, (backup / 'ShiroBot.AiChatPlugin.dll').read_bytes())
        subprocess.run(['/bin/launchctl', 'bootstrap', 'gui/501', str(agent)], check=False, capture_output=True)
        post('plugins/AiChatPlugin/enable')
        raise
    result = {'backup': str(backup), 'storage': sandbox['storage'], 'permanent': sandbox['storage'] + '/permanent',
        'legacy_service_retired': True, 'aichat_sha256': chat_hash, 'playground_sha256': playground_hash}
    (root / 'deployment.json').write_text(json.dumps(result, indent=2))
    print(json.dumps(result, ensure_ascii=False))
