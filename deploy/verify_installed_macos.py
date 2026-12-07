"""Verify the installed Dashboard and final plugin attachment bridge with durable logs."""
import json
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parent
commands = [
    ['/usr/local/bin/python3', str(root / 'verify_macos.py')],
    ['/usr/local/share/dotnet/dotnet', str(root / 'aichat-verification/ShiroBot.AiChatPlugin.Verification.dll'),
     '--playground-live', '/opt/shirobot/plugins/ShiroBot.Plugin.Playground/ShiroBot.Plugin.Playground.dll',
     '/opt/shirobot/python-sandbox/storage', '/opt/shirobot/python-sandbox/storage.sparsebundle', sys.argv[1]],
]
with (root / 'installed-acceptance.log').open('w') as log:
    try:
        for command in commands:
            completed = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, timeout=600)
            if completed.returncode:
                break
        (root / 'installed-acceptance.json').write_text(json.dumps({'exit_code': completed.returncode, 'image': sys.argv[1]}))
    except subprocess.TimeoutExpired:
        (root / 'installed-acceptance.json').write_text(json.dumps({'exit_code': -1, 'error': 'Installed acceptance exceeded 600 seconds'}))
