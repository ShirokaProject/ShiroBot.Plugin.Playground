using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Reflection;
using ShiroBot.Plugin.Playground.Services;
using ShiroBot.SDK.Plugin;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class CommandSessionChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    internal static async Task RunAsync(string root)
    {
        await CommandSessionsMonitorAndCancelAsync(root);
        await ParallelCommandsAndScopedResetAsync(root);
        await LiveResourceChangesAsync(root);
        await CpuPrecisionAsync(root);
        await WorkspaceReuseAcrossMessagesAsync(root);
        await ResourceUpdateRollbackAsync(root);
        await FailedCancellationCleanupIsNotReusedAsync(root);
        if (OperatingSystem.IsMacOS()) await DiskGrowthIsExclusiveAndNeverShrinksAsync(root);
    }

    private sealed class Docker(string storage, string disk) : IStreamingProcessRunner
    {
        internal ConcurrentQueue<string[]> Calls = new();
        internal ConcurrentQueue<string> Executed = new();
        internal ConcurrentDictionary<string, TaskCompletionSource> Started = new();
        internal ConcurrentDictionary<string, TaskCompletionSource> Finish = new();
        internal int UpdatesUntilFailure;
        internal bool Mounted = true, FailAttach, FailRemoval;
        internal TaskCompletionSource? Detaching, AllowDetach;
        internal void DiskSize(int gib) => File.WriteAllText(Path.Combine(disk, "Info.plist"), $"<plist><dict><key>size</key><integer>{gib * 1073741824L}</integer></dict></plist>");
        internal TaskCompletionSource Signal(string code) => Started.GetOrAdd(code, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> args, string? input, int timeout, CancellationToken ct) =>
            Run(command, args, input, ct, null);
        public Task<ProcessResult> RunStreamingAsync(string command, IReadOnlyList<string> args, string? input, int timeout, CancellationToken ct, Action<string> line) =>
            Run(command, args, input, ct, line);
        private async Task<ProcessResult> Run(string command, IReadOnlyList<string> args, string? input, CancellationToken ct, Action<string>? line)
        {
            ct.ThrowIfCancellationRequested();
            if (args.Count >= 2 && args[0] == "--host") args = args.Skip(2).ToArray();
            if (command == "/sbin/mount") return new(0, Mounted ? "disk on " + storage + " (apfs)" : "", "");
            if (command == "/usr/bin/id") return new(0, "1000", "");
            Calls.Enqueue(args.ToArray());
            if (command == "/usr/bin/hdiutil")
            {
                if (args[0] == "detach")
                {
                    Detaching?.TrySetResult();
                    if (AllowDetach is not null) await AllowDetach.Task.WaitAsync(ct);
                    Mounted = false;
                }
                if (args[0] == "resize") DiskSize(int.Parse(args[2].TrimEnd('g')));
                if (args[0] == "attach")
                {
                    if (FailAttach) { FailAttach = false; throw new IOException("simulated attach timeout"); }
                    Mounted = true;
                }
                return new(0, "", "");
            }
            if (args[0] == "image") return new(0, "sha256:" + new string('a', 64) + " 2", "");
            if (args[0] == "inspect") return new(0, string.Join('\n', args.Skip(3).Select(_ => "true")), "");
            if (FailRemoval && args[0] == "rm") return new(1, "", "simulated removal failure");
            if (FailRemoval && args[0] == "ps" && args.Any(a => a.StartsWith("name=^/"))) return new(0, "0123456789ab", "");
            if (args[0] == "update" && Interlocked.Decrement(ref UpdatesUntilFailure) == 0) return new(1, "", "simulated update failure");
            if (args[0] == "exec" && input is not null)
            {
                var code = JsonNode.Parse(input)!["code"]!.GetValue<string>();
                Executed.Enqueue(code);
                line?.Invoke(new JsonObject { ["stream"] = "stdout", ["text"] = code + "-live\n" }.ToJsonString());
                Signal(code).TrySetResult();
                if (code.StartsWith("hold"))
                    await Finish.GetOrAdd(code, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(ct);
                return new(0, new JsonObject { ["exit_code"] = 0, ["timed_out"] = false, ["stdout"] = code + "-done\n", ["stderr"] = "" }.ToJsonString(), "");
            }
            return new(0, "", "");
        }
    }

    private static (SandboxEngine Engine, Docker Process) Setup(string root, PlaygroundConfig? config = null)
    {
        config ??= new PlaygroundConfig { StoragePath = Path.Combine(root, "storage"), DiskImagePath = Path.Combine(root, "disk.sparsebundle"), ReserveMib = 16 };
        Directory.CreateDirectory(config.DiskImagePath);
        var process = new Docker(config.StoragePath, config.DiskImagePath);
        process.DiskSize(config.StorageGib);
        return (new(root, () => config, process), process);
    }
    private static Task<RunResult> Start(SandboxEngine engine, string owner, string turn, string code, CancellationToken ct = default) =>
        engine.StartCommandAsync(owner, turn, "exec", code, [], null, 120, [], [], () => throw new Exception("No snapshots"), 0, ct);
    private static string Id(RunResult result) => result.Result["command_id"]!.GetValue<string>();

    private static async Task CommandSessionsMonitorAndCancelAsync(string root)
    {
        var (engine, docker) = Setup(Path.Combine(root, "commands-monitor"));
        await using var cleanup = engine;
        var turn = new string('a', 32);
        using var request = new CancellationTokenSource();
        var first = await Start(engine, "alice", turn, "hold-alice", request.Token);
        await docker.Signal("hold-alice").Task.WaitAsync(TimeSpan.FromSeconds(3));
        await request.CancelAsync();
        var live = await engine.ReadCommandAsync("alice", Id(first), 0, default);
        Check(live.Result["state"]!.GetValue<string>() == "running" && live.Result["stdout"]!.GetValue<string>() == "hold-alice-live\n", "Start request cancellation stopped the job or live output was lost.");
        Check(engine.ListCommands("alice")["commands"]!.AsArray().Single()!["command_id"]!.GetValue<string>() == Id(first) &&
            engine.ListCommands("bob")["commands"]!.AsArray().Count == 0, "Cross-turn listing lost own command or exposed another owner's command.");
        try { await engine.ReadCommandAsync("bob", Id(first), 0, default, cancel: true); throw new Exception("Other owner cancelled a command."); }
        catch (ArgumentException) { }
        var directory = Path.Combine(engine.Store.Temporary, WorkspaceStore.TaskId("alice", turn));
        File.WriteAllText(Path.Combine(directory, "keep.txt"), "task-data");
        var permanent = Path.Combine(engine.Store.Permanent, "files", "keep.txt");
        File.WriteAllText(permanent, "permanent-data");
        var cancelled = await engine.ReadCommandAsync("alice", Id(first), 1000, default, cancel: true);
        Check(cancelled.Result["state"]!.GetValue<string>() == "cancelled" && cancelled.Result["stdout"]!.GetValue<string>() == "hold-alice-live\n" &&
            File.ReadAllText(Path.Combine(directory, "keep.txt")) == "task-data" && File.ReadAllText(permanent) == "permanent-data", "Target cancellation lost output, files or terminal state.");
        var next = await Start(engine, "alice", turn, "next");
        var completed = await engine.ReadCommandAsync("alice", Id(next), 1000, default);
        Check(completed.Result["state"]!.GetValue<string>() == "completed" && completed.Result["exit_code"]!.GetValue<int>() == 0 &&
            completed.Result["stdout"]!.GetValue<string>() == "next-done\n" && File.Exists(Path.Combine(directory, "keep.txt")), "Command did not resume after cancellation without reset.");
        Console.WriteLine("PASS: CommandSessionsMonitorAndCancelAsync (bounded start, streamed output, request-independent lifetime, owner-only cross-turn list/status/cancel, files retained and next execution succeeds without reset)");
    }

    private static async Task ParallelCommandsAndScopedResetAsync(string root)
    {
        var (engine, docker) = Setup(Path.Combine(root, "commands-parallel"));
        await using var cleanup = engine;
        var turn = new string('b', 32);
        var alice = await Start(engine, "alice", turn, "hold-a");
        var bob = await Start(engine, "bob", turn, "hold-b");
        await Task.WhenAll(docker.Signal("hold-a").Task, docker.Signal("hold-b").Task).WaitAsync(TimeSpan.FromSeconds(3));
        var queued = await Start(engine, "alice", turn, "queued-same-directory");
        var status = await engine.StatusAsync(default).WaitAsync(TimeSpan.FromSeconds(1));
        Check(status["running_commands"]!.GetValue<int>() == 2 && status["max_concurrent_commands"]!.GetValue<int>() == 2 &&
            (await engine.ReadCommandAsync("alice", Id(queued), 0, default)).Result["state"]!.GetValue<string>() == "queued" &&
            !docker.Executed.Contains("queued-same-directory"), "Distinct owners did not run concurrently or the same directory ran concurrently.");
        var workA = Path.Combine(engine.Store.Temporary, WorkspaceStore.TaskId("alice", turn));
        var workB = Path.Combine(engine.Store.Temporary, WorkspaceStore.TaskId("bob", turn));
        File.WriteAllText(Path.Combine(workA, "a.txt"), "a"); File.WriteAllText(Path.Combine(workB, "b.txt"), "b");
        foreach (var file in Directory.GetFiles(engine.Store.State, "*.json"))
        {
            var record = JsonNode.Parse(File.ReadAllText(file))!; record["created"] = 0; File.WriteAllText(file, record.ToJsonString());
        }
        Check(engine.Store.Cleanup().Count == 0 && Directory.Exists(workA) && Directory.Exists(workB), "Cleanup evicted a running or queued task.");
        Check((await engine.ReadCommandAsync("alice", Id(queued), 1000, default, cancel: true)).Result["state"]!.GetValue<string>() == "cancelled" &&
            (await engine.ReadCommandAsync("alice", Id(alice), 0, default)).Result["state"]!.GetValue<string>() == "running", "Cancelling a queued command stopped its running neighbor.");
        await engine.ResetAsync("alice", turn, default).WaitAsync(TimeSpan.FromSeconds(3));
        Check(!Directory.Exists(workA) && File.ReadAllText(Path.Combine(workB, "b.txt")) == "b" &&
            (await engine.ReadCommandAsync("bob", Id(bob), 0, default)).Result["state"]!.GetValue<string>() == "running" &&
            (await engine.ReadCommandAsync("alice", Id(alice), 1000, default)).Result["state"]!.GetValue<string>() == "cancelled",
            "Scoped reset waited behind or cancelled the other user, or retained own active command.");
        docker.Finish["hold-b"].TrySetResult();
        var done = await engine.ReadCommandAsync("bob", Id(bob), 1000, default);
        Check(done.Result["state"]!.GetValue<string>() == "completed" && done.Result["stdout"]!.GetValue<string>() == "hold-b-done\n", "Other user's execution was damaged by reset.");
        var runs = docker.Calls.Where(a => a[0] == "run").ToArray();
        Check(runs.Length == 2 && runs[0].Contains("1344m") && runs[0].Contains("1.75") &&
            runs[1].Contains("576m") && runs[1].Contains("0.75") &&
            docker.Calls.Any(a => a[0] == "update" && a.Contains("576m") && a.Last() == runs[0][Array.IndexOf(runs[0], "--name") + 1]) &&
            docker.Calls.Last(a => a[0] == "update").Contains("1344m") &&
            runs.Select(a => a.Single(x => x.EndsWith(",target=/workspace"))).Distinct().Count() == 2,
            "Concurrent workers exceeded aggregate CPU/memory budget or shared mounts.");
        Check(docker.Calls.Where(a => a[0] == "create").All(a => a.Contains("192m") && a.Contains("0.25")), "Gateway retained its undersized resource budget.");
        Console.WriteLine("PASS: ParallelCommandsAndScopedResetAsync (two owners concurrently, global concurrency cap, queued cancellation isolated, active cleanup protection, reset independent of other user, distinct mounts, summed CPU/RAM budget)");
    }

    private static async Task LiveResourceChangesAsync(string root)
    {
        var data = Path.Combine(root, "live-resource-limits");
        var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
        var (engine, docker) = Setup(data, config);
        await using var cleanup = engine;
        var turn = new string('c', 32);
        var active = await Start(engine, "alice", turn, "hold-resource");
        await docker.Signal("hold-resource").Task.WaitAsync(TimeSpan.FromSeconds(3));
        var creates = docker.Calls.Count(a => a[0] == "run");
        config.CpuCores = 4; config.MemoryMib = 2048;
        await engine.ApplyResourcesAsync(config, default);
        var update = docker.Calls.Last(a => a[0] == "update");
        Check(update[Array.IndexOf(update, "--cpus") + 1] == "3.75" && update[Array.IndexOf(update, "--memory") + 1] == "1856m" &&
            docker.Calls.Count(a => a[0] == "run") == creates && (await engine.ReadCommandAsync("alice", Id(active), 0, default)).Result["state"]!.GetValue<string>() == "running",
            "Hardware edits did not update the same running container or interrupted its command.");
        config.MaxConcurrentCommands = 3;
        await engine.ApplyResourcesAsync(config, default);
        Check((await engine.StatusAsync(default))["max_concurrent_commands"]!.GetValue<int>() == 2 &&
            (await engine.StatusAsync(default))["requested_concurrent_commands"]!.GetValue<int>() == 3, "Concurrency resize interrupted an active command or disappeared.");
        await engine.ReadCommandAsync("alice", Id(active), 1000, default, cancel: true);
        await engine.ApplyResourcesAsync(config, default);
        var status = await engine.StatusAsync(default);
        Check(status["max_concurrent_commands"]!.GetValue<int>() == 3 && status["cpu_cores"]!.GetValue<double>() == 4 && status["memory_mib"]!.GetValue<int>() == 2048,
            "Idle concurrency resize required a plugin reload or lost the updated total budgets.");
        config.MaxConcurrentCommands = 1;
        await engine.ApplyResourcesAsync(config, default);
        Check((await engine.StatusAsync(default))["max_concurrent_commands"]!.GetValue<int>() == 1, "Parallelism could not shrink without reload.");
        Console.WriteLine("PASS: LiveResourceChangesAsync (docker update on active worker preserves command/container, aggregate gateway reservation, live budget status, parallelism applies at idle without reload)");
    }

    internal static async Task CpuPrecisionAsync(string root)
    {
        var data = Path.Combine(root, "cpu-precision");
        var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle"),
            CpuCores = 4, MemoryMib = 2000, MaxConcurrentCommands = 3 };
        var (engine, docker) = Setup(data, config);
        await using var cleanup = engine;
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            var run = await Start(engine, "alice", new string('9', 32), "hold-precision");
            await docker.Signal("hold-precision").Task.WaitAsync(TimeSpan.FromSeconds(3));
            var turn = new string('9', 32);
            var sibling = await Start(engine, "alice", turn, "hold-sibling");
            await docker.Signal("hold-sibling").Task.WaitAsync(TimeSpan.FromSeconds(3));
            var execs = docker.Calls.Where(a => a[0] == "exec" && a.Contains("-i")).ToArray();
            Check(execs.Length == 2 && execs[0][2] == execs[1][2] && docker.Calls.Single(a => a[0] == "run").Contains("1808m") &&
                (await engine.StatusAsync(default))["running_commands"]!.GetValue<int>() == 2, "Concurrent commands did not share one workspace budget.");
            await engine.ReadCommandAsync("alice", Id(sibling), 1000, default, cancel: true);
            Check(!docker.Calls.Any(a => a[0] == "rm") && docker.Calls.Any(a => a.Contains("--cancel")) &&
                (await engine.ReadCommandAsync("alice", Id(run), 0, default)).Result["stdout"]!.GetValue<string>() == "hold-precision-live\n",
                "Cancellation removed a shared container or mixed output.");
            await Start(engine, "bob", turn, "hold-bob");
            await Start(engine, "carol", turn, "hold-carol");
            await Task.WhenAll(docker.Signal("hold-bob").Task, docker.Signal("hold-carol").Task).WaitAsync(TimeSpan.FromSeconds(3));
            var create = docker.Calls.Last(args => args[0] == "run");
            var cpu = create[Array.IndexOf(create, "--cpus") + 1];
            Check(cpu == "1.083333333",
                "Four cores split across three workers produced an unexpected CPU argument: " + cpu);
            var status = await engine.StatusAsync(default);
            Check(status["worker_cpu_cores"]!.GetValue<double>() == 1.083333333 &&
                (decimal)status["worker_cpu_cores"]!.GetValue<double>() * 3 + 0.75m <= 4m,
                "Reported worker allocation differs from Docker or exceeds the total CPU budget.");
            config.CpuCores = 5;
            await engine.ApplyResourcesAsync(config, default);
            var update = docker.Calls.Last(args => args[0] == "update");
            Check(update[Array.IndexOf(update, "--cpus") + 1] == "1.416666666" &&
                docker.Calls.Count(args => args[0] == "run") == 3 &&
                (await engine.ReadCommandAsync("alice", Id(run), 0, default)).Result["state"]!.GetValue<string>() == "running",
                "Fractional CPU hot update was invalid or replaced/interrupted the running container.");
            await engine.ReadCommandAsync("alice", Id(run), 1000, default, cancel: true);
            Console.WriteLine("PASS: CpuPrecisionAsync (4/3 worker creation and 5/3 live update use at most nine decimals, invariant culture, allocation stays within budget)");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previousCulture; }
    }

    internal static async Task WorkspaceReuseAcrossMessagesAsync(string root)
    {
        var data = Path.Combine(root, "workspace-messages");
        var config = new PlaygroundConfig { AllowEveryone = true, StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
        var (engine, process) = Setup(data, config);
        var lifetime = DispatchProxy.Create<IPluginLifetime, ServiceProxy>();
        ((ServiceProxy)(object)lifetime).Call = (method, _) => method.Name == "get_Stopping" ? CancellationToken.None : throw new NotSupportedException(method.Name);
        var context = DispatchProxy.Create<IBotContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Call = (method, _) => method.Name == "get_Lifetime" ? lifetime : throw new NotSupportedException(method.Name);
        var plugin = new Plugin();
        typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, context);
        typeof(PluginBase<PlaygroundConfig>).GetProperty("Settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, config);
        var engineField = typeof(Plugin).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var call = typeof(Plugin).GetMethod("CallAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        engineField.SetValue(plugin, engine);
        async Task<SandboxReply> Call(string action = "exec", string sender = "alice", string channel = "g") =>
            await (Task<SandboxReply>)call.Invoke(plugin, [action, new SandboxCall(new JsonObject { ["command"] = "reuse", ["wait_ms"] = 10000 },
                new("qq", "test", "Group", channel, Guid.NewGuid().ToString("N"), sender, true, false, Guid.NewGuid().ToString("N"))), CancellationToken.None])!;
        async Task<string> Workspace(string sender = "alice", string channel = "g")
        {
            var value = JsonNode.Parse((await Call(sender: sender, channel: channel)).Content)!;
            Check(value["state"]!.GetValue<string>() == "completed", value.ToJsonString());
            return value["workspace_id"]!.GetValue<string>();
        }
        try
        {
            var id = await Workspace();
            var directory = Path.Combine(engine.Store.Temporary, id);
            File.WriteAllText(Path.Combine(directory, "frpc"), "downloaded-client");
            Directory.CreateDirectory(Path.Combine(directory, ".packages"));
            File.WriteAllText(Path.Combine(directory, ".packages", "keep.py"), "temporary-dependency");
            Check(await Workspace() == id && process.Calls.Count(args => args[0] == "run") == 1 &&
                File.ReadAllText(Path.Combine(directory, "frpc")) == "downloaded-client", "A new message lost files or replaced the same workspace/container.");
            var foreign = await Workspace(sender: "bob");
            var otherChannel = await Workspace(channel: "other");
            Check(foreign != id && otherChannel != id && otherChannel != foreign &&
                !File.Exists(Path.Combine(engine.Store.Temporary, foreign, "frpc")), "Shared workspace leaked across users or channels.");
            await engine.DisposeAsync();
            engine = new SandboxEngine(data, () => config, process);
            engineField.SetValue(plugin, engine);
            Check(await Workspace() == id && File.ReadAllText(Path.Combine(directory, ".packages", "keep.py")) == "temporary-dependency",
                "Reload discarded files/dependencies or changed the workspace identity.");
            await Call("reset");
            Check(!Directory.Exists(directory) && Directory.Exists(Path.Combine(engine.Store.Temporary, foreign)) && await Workspace() == id,
                "Cross-message reset missed the reused workspace, removed another user's files, or prevented recovery.");
            Console.WriteLine("PASS: WorkspaceReuseAcrossMessages (provider calls with new task/message IDs reuse files/packages, reload stable, user/channel isolated, reset scoped)");
        }
        finally { await engine.DisposeAsync(); }
    }

    private static async Task ResourceUpdateRollbackAsync(string root)
    {
        var data = Path.Combine(root, "resource-rollback");
        var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
        var (engine, docker) = Setup(data, config);
        await using var cleanup = engine;
        var turn = new string('d', 32);
        var a = await Start(engine, "alice", turn, "hold-rollback-a");
        var b = await Start(engine, "bob", turn, "hold-rollback-b");
        await Task.WhenAll(docker.Signal("hold-rollback-a").Task, docker.Signal("hold-rollback-b").Task).WaitAsync(TimeSpan.FromSeconds(3));
        docker.UpdatesUntilFailure = 2;
        // The host publishes a replacement Settings object only after the hook succeeds.
        var replacement = new PlaygroundConfig { StoragePath = config.StoragePath, DiskImagePath = config.DiskImagePath, CpuCores = 1.5, MemoryMib = 1280 };
        try { await engine.ApplyResourcesAsync(replacement, default); throw new Exception("Failed running-container update was accepted."); }
        catch (IOException) { }
        var rolledBack = docker.Calls.Where(args => args[0] == "update").TakeLast(2).ToArray();
        var status = await engine.StatusAsync(default);
        Check(status["cpu_cores"]!.GetValue<double>() == 2 && status["memory_mib"]!.GetValue<int>() == 1536 &&
            rolledBack.Length == 2 && rolledBack.All(args => args[Array.IndexOf(args, "--cpus") + 1] == "0.75" && args[Array.IndexOf(args, "--memory") + 1] == "576m") &&
            (await engine.ReadCommandAsync("alice", Id(a), 0, default)).Result["state"]!.GetValue<string>() == "running" &&
            (await engine.ReadCommandAsync("bob", Id(b), 0, default)).Result["state"]!.GetValue<string>() == "running", "Update failure lost the old aggregate limits or interrupted a running command.");
        await engine.ReadCommandAsync("alice", Id(a), 1000, default, cancel: true);
        await engine.ReadCommandAsync("bob", Id(b), 1000, default, cancel: true);
        Console.WriteLine("PASS: ResourceUpdateRollbackAsync (second container update fails, both previous limits restored, active commands preserved, replacement config not committed)");
    }

    private static async Task DiskGrowthIsExclusiveAndNeverShrinksAsync(string root)
    {
        var data = Path.Combine(root, "disk-growth");
        var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
        var (engine, docker) = Setup(data, config);
        await using var cleanup = engine;
        await engine.StatusAsync(default);
        var kept = Path.Combine(engine.Store.Permanent, "files", "original.txt");
        File.WriteAllText(kept, "original");
        docker.Detaching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.AllowDetach = new(TaskCreationOptions.RunContinuationsAsynchronously);
        docker.FailAttach = true;
        config.StorageGib = 21;
        var growth = engine.ApplyResourcesAsync(config, default);
        await docker.Detaching.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var status = engine.StatusAsync(default);
        var reset = engine.ResetAsync("alice", new string('e', 32), default);
        var upload = engine.UploadPermanentAsync("new.txt", [1, 2, 3], default);
        Check(!status.IsCompleted && !reset.IsCompleted && !upload.IsCompleted, "Filesystem users entered while the disk was being detached.");
        docker.AllowDetach.TrySetResult();
        await growth.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.WhenAll(status, reset, upload).WaitAsync(TimeSpan.FromSeconds(3));
        Check(docker.Mounted && File.ReadAllText(kept) == "original" && File.ReadAllBytes(Path.Combine(engine.Store.Permanent, "files", "new.txt")).SequenceEqual(new byte[] { 1, 2, 3 }) &&
            docker.Calls.Where(a => a[0] == "attach").All(a => a[1] == config.DiskImagePath), "Failed remount did not recover through the parent image or lost permanent content.");
        var grows = docker.Calls.Count(a => a[0] == "resize");
        config.StorageGib = 10; await engine.ApplyResourcesAsync(config, default);
        config.StorageGib = 15; await engine.ApplyResourcesAsync(config, default);
        Check(grows == 1 && docker.Calls.Count(a => a[0] == "resize") == 1, "Reducing then increasing a quota requested a physical disk shrink.");
        Console.WriteLine("PASS: DiskGrowthIsExclusiveAndNeverShrinksAsync (reset/status/upload excluded during growth, attach exception recovers through parent, permanent bytes preserved, lower quota never shrinks image)");
    }

    private static async Task FailedCancellationCleanupIsNotReusedAsync(string root)
    {
        var (engine, docker) = Setup(Path.Combine(root, "failed-cancel-cleanup"));
        await using var cleanup = engine;
        var turn = new string('f', 32);
        var command = await Start(engine, "alice", turn, "hold-cleanup");
        await docker.Signal("hold-cleanup").Task.WaitAsync(TimeSpan.FromSeconds(3));
        docker.FailRemoval = true;
        var cancelled = await engine.ReadCommandAsync("alice", Id(command), 1000, default, cancel: true);
        Check(cancelled.Result["state"]!.GetValue<string>() == "cancelled" && cancelled.Result["error"]!.GetValue<string>().Contains("无法停止"), "Cancellation hid a cleanup failure.");
        var next = await Start(engine, "alice", turn, "must-not-run");
        var failed = await engine.ReadCommandAsync("alice", Id(next), 1000, default);
        Check(failed.Result["state"]!.GetValue<string>() == "failed" && !docker.Executed.Contains("must-not-run"), "A potentially still-running container accepted another command.");
        docker.FailRemoval = false;
        var recovered = await Start(engine, "alice", turn, "recovered");
        var completed = await engine.ReadCommandAsync("alice", Id(recovered), 1000, default);
        Check(completed.Result["state"]!.GetValue<string>() == "completed" && completed.Result["stdout"]!.GetValue<string>() == "recovered-done\n", "Confirmed cleanup did not restore execution.");
        Console.WriteLine("PASS: FailedCancellationCleanupIsNotReusedAsync (cleanup error retained, surviving worker never reused, execution recovers after confirmed removal)");
    }
}
