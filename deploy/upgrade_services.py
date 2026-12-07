"""Upgrade both plugin DLLs without implicitly registering any model tools."""
import datetime
import hashlib
import json
from pathlib import Path
import shutil
import sys
import tomllib

from deploy_macos import api, bot, install, post, root, write


def manifest(directory):
    return {str(path.relative_to(directory)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in directory.rglob('*') if path.is_file() and not path.is_symlink()}


def main():
    names = [('ShiroBot.Plugin.Playground', 'ShiroBot.Plugin.Playground.dll'),
             ('AiChatPlugin', 'ShiroBot.AiChatPlugin.dll')]
    expected = sys.argv[1:3]
    assert len(expected) == 2, 'Expected Playground and AIChat SHA-256 values'
    state = {item['id']: item['enable'] for item in api('plugins/list')}
    assert all(state.get(plugin) for plugin, _ in names), 'Inspect disabled plugins before upgrading'
    config = tomllib.loads((bot / 'plugins' / names[0][0] / 'config.toml').read_text(encoding='utf-8-sig'))
    permanent = Path(config['storage_path']) / 'permanent'
    before = manifest(permanent)
    original = {}
    backup = bot / ('backup-' + datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '-playground-services')
    backup.mkdir(mode=0o700)
    for (plugin, dll), checksum in zip(names, expected):
        assert hashlib.sha256((root / dll).read_bytes()).hexdigest() == checksum, 'Incoming DLL checksum mismatch'
        destination = backup / plugin
        destination.mkdir()
        for name in [dll, 'config.toml']:
            path = bot / 'plugins' / plugin / name
            original[(plugin, name)] = path.read_bytes()
            shutil.copy2(path, destination / name)
    (root / 'permanent-before.json').write_text(json.dumps(before))
    try:
        post('plugins/AiChatPlugin/disable')
        post('plugins/ShiroBot.Plugin.Playground/disable')
        for plugin, _ in names:
            assert (bot / 'plugins' / plugin / 'config.toml').read_bytes() == original[(plugin, 'config.toml')], 'Configuration changed concurrently'
        for (_, dll), checksum in zip(names, expected):
            install(dll, checksum)
        for plugin, dll in names:
            assert hashlib.sha256((bot / 'plugins' / plugin / dll).read_bytes()).hexdigest() == expected[names.index((plugin, dll))]
        active = api('plugins/AiChatPlugin/config')['config']['tool_use']['plugin_tools']
        previous = tomllib.loads(original[('AiChatPlugin', 'config.toml')].decode('utf-8-sig'))['tool_use']['plugin_tools']
        assert active.get('entries', []) == previous.get('entries', []), 'Upgrade must not register model tools'
        assert active['enabled'] == previous['enabled'] and active['allow_proactive'] == previous['allow_proactive']
        pages = api('plugins/AiChatPlugin/pages')['pages']
        assert any(page['id'] == 'plugin-tools' for page in pages), 'Missing manual registration page'
        rendered = post('plugins/AiChatPlugin/pages/plugin-tools/render')
        assert all('playground.' + operation in json.dumps(rendered) for operation in ['exec', 'run', 'install', 'status', 'reset']), 'Sandbox services not discoverable'
        current = api('plugins/ShiroBot.Plugin.Playground/config')['config']
        assert all(current[key] == config[key] for key in ['storage_path', 'disk_image_path', 'state_path', 'sandbox_image', 'cpu_cores', 'memory_mib', 'storage_gib'])
        assert manifest(permanent) == before, 'Permanent files changed'
    except Exception:
        for plugin, _ in reversed(names):
            post('plugins/' + plugin + '/disable')
        for plugin, dll in names:
            write(bot / 'plugins' / plugin / 'config.toml', original[(plugin, 'config.toml')])
            write(bot / 'plugins' / plugin / (dll + '.disable'), original[(plugin, dll)])
        for plugin, _ in names:
            post('plugins/' + plugin + '/enable')
        raise
    result = {'backup': str(backup), 'plugin_sha256': dict(zip([plugin for plugin, _ in names], expected)),
              'permanent_files_unchanged': len(before), 'registered_tools': len(active.get('entries', [])),
              'manual_registration_page': 'passed'}
    (root / 'deployment.json').write_text(json.dumps(result, indent=2))
    print(json.dumps(result, ensure_ascii=False))


if __name__ == '__main__':
    main()
