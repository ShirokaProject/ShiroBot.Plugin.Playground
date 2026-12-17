using System.Diagnostics;
using System.Text.Json;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class CommandSessionLiveChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    internal static async Task RunAsync(string root, string[] args)
    {
        var config = new PlaygroundConfig { StoragePath = args[1], DiskImagePath = args[2], SandboxImage = args[3],
            StatePath = Path.Combine(root, "command-state"), UpstreamProxy = Environment.GetEnvironmentVariable("PLAYGROUND_VERIFY_UPSTREAM") ?? "" };
        await using var engine = new SandboxEngine(Path.Combine(root, "command-engine"), () => config);
        var turn = Guid.NewGuid().ToString("N");
        var secondTurn = Guid.NewGuid().ToString("N");
        const string alice = "live-command-alice", bob = "live-command-bob";
        Task<RunResult> Start(string owner, string command, int seconds = 120, string? task = null) =>
            engine.StartCommandAsync(owner, task ?? turn, "exec", command, [], "main", seconds, [], [], () => root, 0, default);
        static string Id(RunResult run) => run.Result["command_id"]!.GetValue<string>();
        async Task<RunResult> Until(string owner, string id, Func<RunResult, bool> expected, int seconds = 45)
        {
            var deadline = Stopwatch.StartNew();
            RunResult result;
            do
            {
                result = await engine.ReadCommandAsync(owner, id, 1000, default);
                if (expected(result)) return result;
                Check(result.Result["state"]!.GetValue<string>() is "running" or "queued" or "cancelling", result.Result.ToJsonString());
            } while (deadline.Elapsed < TimeSpan.FromSeconds(seconds));
            throw new Exception("Command did not reach expected state: " + result.Result.ToJsonString());
        }
        try
        {
            var a = await Start(alice, "printf alice > owner.txt; printf alice-running; sleep 120");
            var b = await Start(bob, "printf bob > owner.txt; printf bob-running; sleep 120");
            await Task.WhenAll(Until(alice, Id(a), r => r.Result["stdout"]!.GetValue<string>().Contains("alice-running")),
                Until(bob, Id(b), r => r.Result["stdout"]!.GetValue<string>().Contains("bob-running")));
            var clock = Stopwatch.StartNew();
            var status = await engine.StatusAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
            Check(status["running_commands"]!.GetValue<int>() == 2 && status["max_concurrent_commands"]!.GetValue<int>() == 2, "Live commands did not run concurrently.");
            var statusMilliseconds = clock.Elapsed.TotalMilliseconds;
            config.CpuCores = 1.5; config.MemoryMib = 1280;
            await engine.ApplyResourcesAsync(config, default);
            var runtime = new ProcessRunner();
            var workers = await runtime.RunAsync(config.DockerPath, ["ps", "-q", "--filter", "label=uk.greepar.playground.task=" + WorkspaceStore.TaskId(alice, turn)], null, 10, default);
            var workerId = workers.Output.Trim();
            Check(workers.ExitCode == 0 && !string.IsNullOrWhiteSpace(workerId) && !workerId.Contains('\n'), "Live worker was not uniquely identified.");
            var limits = await runtime.RunAsync(config.DockerPath, ["inspect", "--format", "{{.HostConfig.NanoCpus}} {{.HostConfig.Memory}}", workerId], null, 10, default);
            Check(limits.ExitCode == 0 && limits.Output.Trim() == $"500000000 {448 * 1024 * 1024}" &&
                (await engine.ReadCommandAsync(alice, Id(a), 0, default)).Result["state"]!.GetValue<string>() == "running" &&
                (await engine.ReadCommandAsync(bob, Id(b), 0, default)).Result["state"]!.GetValue<string>() == "running", "Real docker update did not apply within budget or interrupted a command.");
            config.CpuCores = 2; config.MemoryMib = 1536;
            await engine.ApplyResourcesAsync(config, default);
            Console.WriteLine("PASS: LiveRunningResourceUpdate (running workers lowered to total 1.5 CPU/1280 MiB including gateways, Docker inspect confirms 0.5 CPU/448 MiB, restored without interrupting commands)");
            try { await engine.ReadCommandAsync(bob, Id(a), 0, default, cancel: true); throw new Exception("Foreign cancellation accepted."); }
            catch (ArgumentException) { }
            var cancelled = await engine.ReadCommandAsync(alice, Id(a), 10000, default, cancel: true);
            Check(cancelled.Result["state"]!.GetValue<string>() == "cancelled" && cancelled.Result["stdout"]!.GetValue<string>() == "alice-running" &&
                (await engine.ReadCommandAsync(bob, Id(b), 0, default)).Result["state"]!.GetValue<string>() == "running", "Cancelling Alice damaged Bob or lost output.");
            var keep = await Start(alice, "set -eu; test \"$(cat owner.txt)\" = alice; python -c 'from pathlib import Path; q,p=map(int,Path(\"/sys/fs/cgroup/cpu.max\").read_text().split()); assert q/p==0.75; assert Path(\"/sys/fs/cgroup/memory.max\").read_text().strip()==str(576*1024*1024)'; printf files-retained");
            Check((await Until(alice, Id(keep), r => r.Result["state"]!.GetValue<string>() == "completed")).Result["stdout"]!.GetValue<string>() == "files-retained", "Cancel removed workspace or worker budgets exceeded total.");
            await engine.ResetAsync(alice, turn, default).WaitAsync(TimeSpan.FromSeconds(15));
            Check((await engine.ReadCommandAsync(bob, Id(b), 0, default)).Result["state"]!.GetValue<string>() == "running", "Reset blocked behind or interrupted other owner.");
            await engine.ReadCommandAsync(bob, Id(b), 10000, default, cancel: true);
            var verifyB = await Start(bob, "set -eu; test \"$(cat owner.txt)\" = bob; printf bob-files-retained");
            Check((await Until(bob, Id(verifyB), r => r.Result["state"]!.GetValue<string>() == "completed")).Result["stdout"]!.GetValue<string>() == "bob-files-retained", "Other owner's workspace changed.");
            Console.WriteLine($"PASS: LiveParallelCommandSessions (two Docker commands active, live stdout, foreign cancellation denied, cancel preserves files, reset independent, workers+gateways total 2 CPU/1536 MiB, status={statusMilliseconds:F1}ms)");

            var download = await Start(alice, "set -eu; mkdir -p remotion-test; cd remotion-test; npm init -y >/dev/null; npm install --ignore-scripts --no-audit --no-fund --fetch-retries=2 --fetch-retry-mintimeout=1000 --fetch-retry-maxtimeout=2000 --fetch-timeout=20000 --maxsockets=8 remotion@4.0.549 @remotion/cli@4.0.549 react react-dom; node -e 'if(require(\"remotion/package.json\").version!==\"4.0.549\") process.exit(1); console.log(\"remotion-install-ok\")'; curl -fsSL --max-time 20 -o /dev/null -w ' google=%{http_code}' https://google.com", 240, secondTurn);
            var package = await Start(bob, "set -eu; npm install --ignore-scripts --no-audit --no-fund --fetch-retries=2 --maxsockets=4 is-number@7.0.0; node -e 'if(!require(\"is-number\")(42))process.exit(1); console.log(\"parallel-npm-ok\")'", 120, secondTurn);
            var lightweight = await Until(bob, Id(package), r => r.Result["state"]!.GetValue<string>() == "completed", 180);
            Check(lightweight.Result["exit_code"]!.GetValue<int>() == 0 && lightweight.Result["stdout"]!.GetValue<string>().Contains("parallel-npm-ok"), lightweight.Result.ToJsonString());
            var installed = await Until(alice, Id(download), r => r.Result["state"]!.GetValue<string>() == "completed", 260);
            Check(installed.Result["exit_code"]!.GetValue<int>() == 0 && installed.Result["stdout"]!.GetValue<string>().Contains("remotion-install-ok") &&
                installed.Result["stdout"]!.GetValue<string>().Contains("google=200"), installed.Result.ToJsonString());
            Console.WriteLine("PASS: LiveParallelNpmProxy (Remotion CLI dependency tree plus second user's npm install through configured upstream; Remotion 4.0.549 loads; Google HTTP 200; lifecycle scripts intentionally disabled during acceptance)");
        }
        finally
        {
            foreach (var owner in new[] { alice, bob }) foreach (var task in new[] { turn, secondTurn }) await engine.ResetAsync(owner, task, default);
        }
    }
}
