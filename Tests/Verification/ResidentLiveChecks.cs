using System.Diagnostics;
using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class ResidentLiveChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task RunAsync(string root, string[] args)
    {
        var config = new PlaygroundConfig { StoragePath = args[1], DiskImagePath = args[2], SandboxImage = args[3],
            StatePath = Path.Combine(root, "resident-state"), UpstreamProxy = Environment.GetEnvironmentVariable("PLAYGROUND_VERIFY_UPSTREAM") ?? "" };
        var clock = new Clock();
        await using var engine = new SandboxEngine(Path.Combine(root, "resident-engine"), () => config, time: clock);
        var task = Guid.NewGuid().ToString("N");
        async Task<(RunResult Result, double Seconds)> Run(string code, int timeout = 60)
        {
            var start = Stopwatch.StartNew();
            var result = await engine.ExecuteAsync("resident-live", task, "exec", code, [], "main", timeout, [], [], () => root, default);
            return (result, start.Elapsed.TotalSeconds);
        }
        try
        {
            var cold = await Run("cat /etc/hostname; printf saved > keep.txt; python -c 'import sys; assert sys.prefix == \"/permanent/envs/main\"'; curl -fsSL --max-time 30 -o /dev/null -w '%{http_code}\\n' https://google.com");
            Check(cold.Result.Result["exit_code"]!.GetValue<int>() == 0, "Configured upstream failed: " + cold.Result.Result.ToJsonString());
            var lines = cold.Result.Result["stdout"]!.GetValue<string>().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Check(lines.Length == 2 && lines[1] == "200", "Google did not return HTTP 200 through configured upstream.");
            var warm = await Run("cat /etc/hostname; test \"$(cat keep.txt)\" = saved; printf warm");
            Check(warm.Result.Result["exit_code"]!.GetValue<int>() == 0 && warm.Result.Result["stdout"]!.GetValue<string>() == lines[0] + "\nwarm", "Repeated command did not reuse the actual container and task files.");
            Check((await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>(), "Container was not retained after success.");
            var detached = await Run("python -c 'import subprocess; from pathlib import Path; p=subprocess.Popen([\"sleep\",\"120\"],start_new_session=True); Path(\"detached.pid\").write_text(str(p.pid))'");
            Check(detached.Result.Result["exit_code"]!.GetValue<int>() == 0, detached.Result.Result.ToJsonString());
            var reaped = await Run("python -c 'from pathlib import Path; p=Path(\"/proc\")/Path(\"detached.pid\").read_text()/\"stat\"; assert not p.exists() or p.read_text().split()[2] == \"Z\"; print(\"reaped\")'");
            Check(reaped.Result.Result["exit_code"]!.GetValue<int>() == 0 && reaped.Result.Result["stdout"]!.GetValue<string>() == "reaped\n", "Detached child survived command completion.");
            var privateAddress = await Run("test \"$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 http://169.254.169.254/)\" = 403");
            Check(privateAddress.Result.Result["exit_code"]!.GetValue<int>() == 0, "Resident gateway allowed metadata access.");
            clock.Now += TimeSpan.FromSeconds(config.ContainerIdleSeconds);
            await engine.CleanupAsync(default);
            Check(!(await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>(), "Idle resident container was not reclaimed.");
            var restarted = await Run("cat /etc/hostname; test \"$(cat keep.txt)\" = saved; printf restarted");
            Check(restarted.Result.Result["exit_code"]!.GetValue<int>() == 0 && restarted.Result.Result["stdout"]!.GetValue<string>() != lines[0] + "\nrestarted" &&
                restarted.Result.Result["stdout"]!.GetValue<string>().EndsWith("\nrestarted"), "Idle restart lost files or did not recreate the container.");
            var timeout = await Run("sleep 120 & wait", 1);
            Check(timeout.Result.Result["timed_out"]!.GetValue<bool>() && !(await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>(), "Timeout did not destroy the resident container.");
            Console.WriteLine($"PASS: LiveResidentReuseAndProxy (Google HTTP 200 via configured upstream; actual container ID reused; cold={cold.Seconds:F3}s including Google, warm={warm.Seconds:F3}s; detached child killed; metadata blocked; idle restart retains files; timeout destroys container)");
        }
        finally { await engine.ResetAsync("resident-live", task, default); }
    }
}
