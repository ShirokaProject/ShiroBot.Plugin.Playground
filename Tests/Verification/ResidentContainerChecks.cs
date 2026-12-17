using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class ResidentContainerChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    internal static async Task RunAsync(string root)
    {
        await ReuseIdleAndTaskIsolationAsync(root);
        await ResidentFailureAndConfigurationAsync(root);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Docker(string storage) : IProcessRunner
    {
        public List<string[]> Calls = [];
        public bool Healthy = true;
        public bool FailExecution;
        public bool Block;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts => Calls.Count(args => args[0] == "run");
        public int Gateways => Calls.Count(args => args[0] == "create");
        public int Removals => Calls.Count(args => args[0] == "rm");
        public async Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> args, string? input, int timeoutSeconds, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (args.Count >= 2 && args[0] == "--host") args = args.Skip(2).ToArray();
            if (command == "/sbin/mount") return new(0, "disk on " + storage + " (apfs)", "");
            if (command == "/usr/bin/id") return new(0, "1000", "");
            Calls.Add(args.ToArray());
            if (args[0] == "image") return new(0, "sha256:" + new string('a', 64) + " 2", "");
            if (args[0] == "inspect") return new(0, string.Join('\n', args.Skip(3).Select(_ => Healthy ? "true" : "false")), "");
            if (args[0] == "exec" && input is not null)
            {
                if (FailExecution) return new(1, "", "worker failed");
                if (Block) { Started.TrySetResult(); await Finish.Task.WaitAsync(ct); }
                return new(0, new JsonObject { ["exit_code"] = 0, ["stdout"] = JsonNode.Parse(input)!["code"]!.GetValue<string>(), ["timed_out"] = false }.ToJsonString(), "");
            }
            return new(0, "", "");
        }
    }

    private static (SandboxEngine Engine, Docker Process, PlaygroundConfig Config, Clock Time) Setup(string root)
    {
        var config = new PlaygroundConfig { StoragePath = Path.Combine(root, "storage"), DiskImagePath = Path.Combine(root, "disk.sparsebundle"), ReserveMib = 16, MaxConcurrentCommands = 1 };
        Directory.CreateDirectory(config.DiskImagePath);
        var docker = new Docker(config.StoragePath);
        var time = new Clock();
        return (new(root, () => config, docker, time: time), docker, config, time);
    }

    private static Task<RunResult> Run(SandboxEngine engine, string owner = "alice", CancellationToken ct = default) =>
        engine.ExecuteAsync(owner, new string('a', 32), "exec", "printf ok", [], null, 30, [], [], () => throw new Exception("No snapshots"), ct);

    private static async Task ReuseIdleAndTaskIsolationAsync(string root)
    {
        var (engine, process, config, clock) = Setup(Path.Combine(root, "resident-reuse"));
        await using var cleanup = engine;
        await Run(engine);
        var alice = engine.Store.Open("alice", new string('a', 32));
        File.WriteAllText(Path.Combine(alice.Directory, "keep.txt"), "task-data");
        var permanent = Path.Combine(engine.Store.Permanent, "files", "keep.txt");
        File.WriteAllText(permanent, "permanent");
        clock.Now += TimeSpan.FromSeconds(299);
        Check((await Run(engine)).Result["stdout"]!.GetValue<string>() == "printf ok" && process.Starts == 1 && process.Gateways == 1 && process.Removals == 0, "Warm calls started or removed containers.");
        var executions = process.Calls.Where(args => args[0] == "exec" && args.Contains("/sandbox_runner.py")).ToArray();
        Check(executions.Length == 2 && executions[0][2] == executions[1][2], "Warm commands used different worker containers.");
        clock.Now += TimeSpan.FromSeconds(299);
        await engine.CleanupAsync(default);
        Check(process.Removals == 0, "Idle deadline was not renewed after execution.");
        clock.Now += TimeSpan.FromSeconds(1);
        await engine.CleanupAsync(default);
        Check(process.Removals == 2 && !(await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>() &&
            File.ReadAllText(Path.Combine(alice.Directory, "keep.txt")) == "task-data" && File.ReadAllText(permanent) == "permanent", "Idle cleanup did not stop both containers while preserving files.");
        await Run(engine);
        await Run(engine, "bob");
        Check(process.Starts == 3 && process.Gateways == 2 && process.Removals == 3, "Task switching did not replace only the worker.");
        var mounts = process.Calls.Where(args => args[0] == "run").Select(args => args.Single(arg => arg.EndsWith(",target=/workspace"))).ToArray();
        Check(mounts[0] == mounts[1] && mounts[2] != mounts[1] && mounts[2].Contains(WorkspaceStore.TaskId("bob", new string('a', 32))), "Task switching reused another owner's workspace.");
        await engine.ResetAsync("alice", new string('a', 32), default);
        Check(process.Removals == 3 && (await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>(), "Reset of a different task stopped the current container.");
        await engine.ResetAsync("bob", new string('a', 32), default);
        Check(process.Removals == 5 && !(await engine.StatusAsync(default))["container_ready"]!.GetValue<bool>(), "Reset retained the resident worker/gateway.");
        await Run(engine);
        await engine.DisposeAsync();
        Check(process.Removals == 7 && File.ReadAllText(permanent) == "permanent", "Plugin unload leaked containers or removed permanent content.");
        Console.WriteLine("PASS: ReuseIdleAndTaskIsolationAsync (same worker reused, renewed idle deadline, stop at deadline, files retained, task mount isolation, scoped reset, unload cleanup)");
    }

    private static async Task ResidentFailureAndConfigurationAsync(string root)
    {
        var (engine, process, config, clock) = Setup(Path.Combine(root, "resident-failure"));
        await using var cleanup = engine;
        await Run(engine);
        config.UpstreamProxy = "http://host.docker.internal:7897";
        await Run(engine);
        Check(process.Starts == 2 && process.Gateways == 2 && process.Removals == 2 && process.Calls.Last(args => args[0] == "create").Contains("PLAYGROUND_UPSTREAM_PROXY=" + config.UpstreamProxy), "Proxy hot reload reused stale gateway settings.");
        process.Healthy = false;
        await Run(engine);
        process.Healthy = true;
        Check(process.Starts == 3 && process.Gateways == 3 && process.Removals == 4, "Dead worker/gateway did not recover.");
        process.FailExecution = true;
        try { await Run(engine); throw new Exception("Broken worker accepted."); } catch (IOException) { }
        Check(process.Removals == 6, "Execution failure retained the resident containers.");
        process.FailExecution = false;
        config.ContainerIdleSeconds = 0;
        await Run(engine);
        Check(process.Starts == 4 && process.Removals == 8, "Zero idle setting did not restore immediate cleanup.");
        config.ContainerIdleSeconds = 300;
        process.Block = true;
        using var stop = new CancellationTokenSource();
        var active = Run(engine, ct: stop.Token);
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Now += TimeSpan.FromHours(1);
        Check(await engine.CleanupAsync(default).WaitAsync(TimeSpan.FromSeconds(1)) == 0 && process.Removals == 8, "Idle cleanup interrupted a running command.");
        await stop.CancelAsync();
        try { await active; throw new Exception("Cancellation ignored."); } catch (OperationCanceledException) { }
        Check(process.Removals == 10, "Cancellation left the task running in Docker.");
        process.Block = false;
        await Run(engine);
        Check(process.Starts == 6 && process.Gateways == 6, "Execution did not recover after cancellation.");
        Console.WriteLine("PASS: ResidentFailureAndConfigurationAsync (proxy hot reload, dead container recovery, failed exec cleanup, immediate mode, active commands excluded from idle cleanup, cancellation and recovery)");
    }
}
