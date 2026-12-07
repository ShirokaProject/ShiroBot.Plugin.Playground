"""Run the long container acceptance check with durable logs and an exit status."""
import json
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parent
result = root / 'acceptance.json'
command = ['/usr/local/share/dotnet/dotnet', str(root / 'verification/ShiroBot.Plugin.Playground.Verification.dll'),
           '--live', '/opt/shirobot/python-sandbox/storage', '/opt/shirobot/python-sandbox/storage.sparsebundle', sys.argv[1]]
with (root / 'acceptance.log').open('w') as log:
    try:
        completed = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, timeout=600)
        result.write_text(json.dumps({'exit_code': completed.returncode, 'image': sys.argv[1]}))
    except subprocess.TimeoutExpired:
        result.write_text(json.dumps({'exit_code': -1, 'error': 'Container acceptance exceeded 600 seconds'}))
