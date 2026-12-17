"""Run the actual streaming runner without requiring Docker."""
import importlib.util
import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from contextlib import redirect_stdout

spec = importlib.util.spec_from_file_location('runner', Path(__file__).parents[2] / 'Runtime/runner.py')
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class StreamingRunner(unittest.TestCase):
    def run_command(self, command, timeout=3):
        with tempfile.TemporaryDirectory() as directory, redirect_stdout(io.StringIO()) as output:
            work = Path(directory)
            result = runner.execute_stream(command, work, os.environ.copy(), timeout, work)
            return result, [json.loads(line) for line in output.getvalue().splitlines()]

    def test_closed_output_streams_do_not_kill_running_command(self):
        result, events = self.run_command([sys.executable, '-c',
            'import os,time; os.close(1); os.close(2); time.sleep(.2); raise SystemExit(23)'])
        self.assertEqual(result['exit_code'], 23)
        self.assertFalse(result['timed_out'])
        self.assertEqual(events, [])

    def test_closed_streams_still_obey_timeout(self):
        result, _ = self.run_command([sys.executable, '-c',
            'import os,time; os.close(1); os.close(2); time.sleep(30)'], timeout=.2)
        self.assertTrue(result['timed_out'])
        self.assertEqual(result['exit_code'], -9)

    def test_live_output_and_final_diagnostics_agree(self):
        result, events = self.run_command([sys.executable, '-c',
            'import sys; print("hello 世界"); print("failed", file=sys.stderr); raise SystemExit(7)'])
        self.assertEqual(result['stdout'], 'hello 世界\n')
        self.assertEqual(result['stderr'], 'failed\n')
        self.assertEqual(result['exit_code'], 7)
        self.assertFalse(result['timed_out'])
        for stream in ('stdout', 'stderr'):
            self.assertEqual(''.join(e['text'] for e in events if e['stream'] == stream), result[stream])


if __name__ == '__main__':
    unittest.main()
