using System.Reflection;
using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

internal static class RecoveryCommandChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    internal static async Task RunAsync(string root)
    {
        await ResetCancelsRunningAndQueuedAsync(root);
        await QueueWaitIsBoundedAsync(root);
        await BareCommandSwitchAndIsolationAsync(root);
        await ProxyConfigurationAndCredentialIsolationAsync(root);
    }

    private static (SandboxEngine Engine, CommandProcess Process, PlaygroundConfig Config) Setup(string directory, TimeSpan? queue = null)
    {
        var config = new PlaygroundConfig { StoragePath = Path.Combine(directory, "storage"), DiskImagePath = Path.Combine(directory, "disk.sparsebundle"), MaxConcurrentCommands = 1 };
        Directory.CreateDirectory(config.DiskImagePath);
        var process = new CommandProcess(config.StoragePath);
        return (new(directory, () => config, process, queue), process, config);
    }

    private static Task<RunResult> Run(SandboxEngine engine, string owner, string turn, string code) =>
        engine.ExecuteAsync(owner, turn, "exec", code, [], null, 30, [], [], () => throw new Exception("No snapshots requested."), default);

    private static async Task ExpectReset(Task<RunResult> operation)
    {
        try { await operation; throw new Exception("Reset did not interrupt execution."); }
        catch (IOException ex) { Check(ex.Message.Contains("reset"), "Interrupted operation lost reset diagnostic."); }
    }

    private static async Task ResetCancelsRunningAndQueuedAsync(string root)
    {
        var directory = Path.Combine(root, "reset-recovery");
        var (engine, process, config) = Setup(directory);
        var turn = new string('a', 32);
        await Run(engine, "alice", turn, "warmup");
        var own = engine.Store.Open("alice", turn);
        Directory.CreateDirectory(Path.Combine(own.Directory, ".packages"));
        File.WriteAllText(Path.Combine(own.Directory, ".packages", "temp.py"), "temporary");
        var other = engine.Store.Open("bob", turn);
        File.WriteAllText(Path.Combine(other.Directory, "keep.txt"), "other-task");
        var permanent = Path.Combine(engine.Store.Permanent, "envs", "main");
        Directory.CreateDirectory(permanent);
        File.WriteAllText(Path.Combine(permanent, "keep.txt"), "permanent");
        var blocked = Run(engine, "alice", turn, "block");
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = Run(engine, "alice", turn, "must-not-run");
        var otherRun = Run(engine, "bob", turn, "other");
        await engine.ResetAsync("alice", turn, default).WaitAsync(TimeSpan.FromSeconds(3));
        await ExpectReset(blocked);
        await ExpectReset(queued);
        Check((await otherRun).Result["stdout"]!.GetValue<string>() == "other", "Reset interrupted another user's task.");
        Check(!Directory.Exists(own.Directory) && !File.Exists(Path.Combine(engine.Store.State, own.Id + ".json")) &&
            File.ReadAllText(Path.Combine(other.Directory, "keep.txt")) == "other-task" && File.ReadAllText(Path.Combine(permanent, "keep.txt")) == "permanent", "Reset deleted foreign or permanent files, or retained temporary packages.");
        Check(!process.Codes.Contains("must-not-run") && process.Removed.Contains(process.OrphanContainer) && process.Removed.Contains(process.OrphanNetwork) &&
            process.RecoveryFilters.All(args => args.Contains("label=uk.greepar.playground.task=" + own.Id) && args.Any(arg => arg.StartsWith("label=uk.greepar.playground.owner="))), "Reset did not scope orphan cleanup to both owner and task.");
        Check((await Run(engine, "alice", turn, "recovered")).Result["stdout"]!.GetValue<string>() == "recovered", "Execution could not resume after reset.");
        var restarted = new SandboxEngine(directory, () => config, process);
        await restarted.ResetAsync("alice", turn, default);
        Check(!Directory.Exists(own.Directory) && Directory.Exists(other.Directory) && File.ReadAllText(Path.Combine(permanent, "keep.txt")) == "permanent", "Reset after restart lost task scoping.");
        Console.WriteLine("PASS: ResetCancelsRunningAndQueuedAsync (interrupt active/queued commands, exact orphan filters, restart recovery, subsequent execution, foreign/permanent data preserved)");
    }

    private static async Task QueueWaitIsBoundedAsync(string root)
    {
        var (engine, process, _) = Setup(Path.Combine(root, "bounded-queue"), TimeSpan.FromMilliseconds(50));
        var turn = new string('b', 32);
        var blocked = Run(engine, "alice", turn, "block");
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { await Run(engine, "bob", turn, "must-not-run").WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Unbounded queue accepted."); }
        catch (IOException ex) { Check(ex.Message.Contains("排队已超时") && ex.Message.Contains("取消") && !ex.Message.Contains("可调用 playground.reset"), "Queue timeout incorrectly recommended destructive reset."); }
        Check(process.Codes.SequenceEqual(new[] { "block" }), "Expired queue entry reached Docker.");
        await engine.ResetAsync("alice", turn, default);
        await ExpectReset(blocked);
        Console.WriteLine("PASS: QueueWaitIsBoundedAsync (bounded queue, reset instructions, no late execution)");
    }

    private static async Task BareCommandSwitchAndIsolationAsync(string root)
    {
        var (engine, process, config) = Setup(Path.Combine(root, "bare-commands"));
        var writes = new List<(string Key, object? Value)>();
        var settings = DispatchProxy.Create<IConfigContext, ServiceProxy>();
        ((ServiceProxy)(object)settings).Call = (method, args) => {
            if (method.Name == "SetValue") { writes.Add(((string)args![0]!, args[1])); return null; }
            throw new NotSupportedException(method.Name);
        };
        var bot = DispatchProxy.Create<IBotContext, ServiceProxy>();
        ((ServiceProxy)(object)bot).Call = (method, args) => method.Name switch {
            "get_Config" => settings, "IsAdmin" => ((UserReference)args![0]!).UserId == "admin", _ => throw new NotSupportedException(method.Name) };
        var plugin = new Plugin();
        typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, bot);
        typeof(PluginBase<PlaygroundConfig>).GetProperty("Settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, config);
        typeof(Plugin).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, engine);
        var message = new MessageEvent { Platform = "qq", InstanceId = "test", MessageId = "1", Channel = Channel.Group("g"), Sender = new("alice"), Segments = [] };
        Check(Plugin.TryBareCommand("#PL\nprintf 42 | cat", out var code) && code == "printf 42 | cat" && !Plugin.TryBareCommand("#playground", out _) && !Plugin.TryBareCommand("#please", out _), "Bare command prefix consumed other commands or changed the script.");
        Check((await plugin.BareCommandAsync(message, "printf 42", default))!.Contains("没有使用权限") && process.Codes.Count == 0, "Default admin-only configuration allowed non-admin bare command.");
        config.AllowEveryone = true;
        Check((await plugin.BareCommandAsync(message, "printf 42", default))!.Contains("已关闭") && process.Codes.Count == 0, "Disabled bare commands reached Docker.");
        Check((await plugin.BareCommandAsync(message, "on", default))!.Contains("仅管理员") && writes.Count == 0 && !config.BareCommandsEnabled, "Non-admin toggled bare execution.");
        var admin = message with { Sender = new("admin") };
        await plugin.BareCommandAsync(admin, "on", default);
        Check(config.BareCommandsEnabled && writes is [("bare_commands_enabled", true)], "Toggle failed to persist only its own setting.");
        Check((await plugin.BareCommandAsync(message, "printf 42 | cat", default))!.Contains("printf 42 | cat") && process.Codes.SequenceEqual(new[] { "printf 42 | cat" }), "Raw shell command was modified or not executed.");
        var task = Plugin.BareTask(message);
        Check(task == Plugin.BareTask(message with { MessageId = "2" }) && task != Plugin.BareTask(message with { Sender = new("bob") }) && task != Plugin.BareTask(message with { Channel = Channel.Group("other") }), "Bare tasks do not persist across messages or leak between users/channels.");
        var work = engine.Store.Open(task.Owner, task.Turn);
        File.WriteAllText(Path.Combine(work.Directory, "remove.txt"), "temp");
        await plugin.BareCommandAsync(admin, "off", default);
        Check(!config.BareCommandsEnabled && (await plugin.BareCommandAsync(message, "status", default))!.Contains("cpu_cores"), "Off switch disabled recovery/status.");
        Check((await plugin.BareCommandAsync(message, "reset", default))!.Contains("已中止并重置") && !Directory.Exists(work.Directory), "Reset unavailable while bare execution is off.");
        config.AllowEveryone = false;
        Check((await plugin.BareCommandAsync(message, "reset", default))!.Contains("没有使用权限"), "Bare reset bypassed plugin permissions.");
        Console.WriteLine("PASS: BareCommandSwitchAndIsolationAsync (exact #pl parsing, admin on/off persistence, raw Bash, stable scoped task, status/reset while off, provider permissions)");
    }

    private sealed class CommandProcess(string storage) : IProcessRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Codes { get; } = [];
        public List<string> Removed { get; } = [];
        public List<string[]> RecoveryFilters { get; } = [];
        public List<string[]> ProxyCreates { get; } = [];
        public List<string[]> TaskRuns { get; } = [];
        public string OrphanContainer => new('c', 12);
        public string OrphanNetwork => new('d', 12);
        public async Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> args, string? input, int timeoutSeconds, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (args.Count >= 2 && args[0] == "--host") args = args.Skip(2).ToArray();
            if (command == "/sbin/mount") return new(0, "disk on " + storage + " (apfs)", "");
            if (command == "/usr/bin/id") return new(0, "1000", "");
            if (args[0] == "inspect") return new(0, args.Count == 5 ? "true\ntrue\n" : "true\n", "");
            if (args.Count > 1 && args[0] == "image" && args[1] == "inspect") return new(0, "sha256:" + new string('a', 64) + " 2\n", "");
            if (args[0] == "ps" || args.Count > 1 && args[0] == "network" && args[1] == "ls")
            {
                if (args.Any(arg => arg.StartsWith("label=uk.greepar.playground.task=")))
                {
                    RecoveryFilters.Add(args.ToArray());
                    return new(0, args[0] == "ps" ? OrphanContainer : OrphanNetwork, "");
                }
            }
            if (args[0] == "rm" || args.Count > 1 && args[0] == "network" && args[1] == "rm") Removed.Add(args[^1]);
            if (args[0] == "create") ProxyCreates.Add(args.ToArray());
            if (args[0] == "run")
            {
                TaskRuns.Add(args.ToArray());
            }
            if (args[0] == "exec" && input is not null)
            {
                var code = JsonNode.Parse(input!)!["code"]!.GetValue<string>();
                Codes.Add(code);
                if (code == "block")
                {
                    Started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                return new(0, new JsonObject { ["exit_code"] = 0, ["stdout"] = code, ["stderr"] = "", ["timed_out"] = false }.ToJsonString(), "");
            }
            return new(0, "", "");
        }
    }

    private static async Task ProxyConfigurationAndCredentialIsolationAsync(string root)
    {
        foreach (var invalid in new[] { "ftp://proxy.example", "http://", "http://proxy.example/path", "socks5://proxy.example:0", "http://proxy.example?q=x", "http://proxy.example\n", "http://host.docker.container:7897" })
        {
            try { new PlaygroundConfig { UpstreamProxy = invalid }.Validate(); throw new Exception("Invalid proxy accepted: " + invalid); }
            catch (ArgumentException) { }
        }
        var (engine, process, config) = Setup(Path.Combine(root, "proxy-configuration"));
        foreach (var address in new[] { "http://user:private-secret@host.docker.internal:7890", "https://user:private-secret@proxy.example:8443", "socks5://user:private-secret@proxy.example:1080" })
        {
            config.UpstreamProxy = address; config.Validate();
            await Run(engine, "proxy-check", new string('c', 32), "printf 42");
            Check(process.ProxyCreates[^1].Contains("PLAYGROUND_UPSTREAM_PROXY=" + address) && process.TaskRuns[^1].All(arg => !arg.Contains("private-secret") && !arg.Contains("PLAYGROUND_UPSTREAM_PROXY")), "Proxy credentials leaked into task arguments or did not reach the gateway.");
            var mount = process.ProxyCreates[^1].Single(arg => arg.EndsWith(",target=/sandbox_proxy.py,readonly"));
            var path = mount["type=bind,source=".Length..^",target=/sandbox_proxy.py,readonly".Length];
            Check(File.ReadAllText(path).Contains("def upstream_connect"), "Final DLL did not embed the updated proxy.");
        }
        var status = await engine.StatusAsync(default);
        Check(status["upstream_proxy_enabled"]!.GetValue<bool>() && !status.ToJsonString().Contains("private-secret") && !status.ToJsonString().Contains("proxy.example"), "Status exposed the proxy address/credentials.");
        Console.WriteLine("PASS: ProxyConfigurationAndCredentialIsolationAsync (HTTP/HTTPS/SOCKS5 validation, embedded gateway, gateway-only credentials, redacted status)");
    }
}
