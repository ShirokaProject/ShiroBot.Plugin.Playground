using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

internal static class RecoveryLiveChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    internal static async Task RunAsync(string root, string[] args)
    {
        var config = new PlaygroundConfig { StoragePath = args[1], DiskImagePath = args[2], SandboxImage = args[3], StatePath = Path.Combine(root, "live-state"), BareCommandsEnabled = true };
        await using var engine = new SandboxEngine(Path.Combine(root, "live-engine"), () => config);
        var turn = Guid.NewGuid().ToString("N");
        var otherTurn = Guid.NewGuid().ToString("N");
        Task<RunResult> Shell(string script) => engine.ExecuteAsync("live-recovery", turn, "exec", script, [], "main", 120, [], [], () => throw new Exception("No snapshots expected"), default);
        try
        {
            Check((await Shell("printf seed > before.txt; python -c 'import sys; assert sys.prefix == \"/permanent/envs/main\"' ")).Result["exit_code"]!.GetValue<int>() == 0, "Original permanent environment unavailable.");
            var own = engine.Store.Open("live-recovery", turn);
            var other = engine.Store.Open("live-recovery", otherTurn);
            File.WriteAllText(Path.Combine(other.Directory, "keep.txt"), "foreign-task");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(own.Directory, "running.signal") { EnableRaisingEvents = true };
            watcher.Created += (_, _) => ready.TrySetResult();
            var blocked = Shell("printf running > running.signal; sleep 120; printf should-not-run");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(45));
            var queued = Shell("printf queued-should-not-run");
            await engine.ResetAsync("live-recovery", turn, default).WaitAsync(TimeSpan.FromSeconds(90));
            foreach (var pending in new[] { blocked, queued })
            {
                try { await pending; throw new Exception("Reset allowed interrupted Docker execution to complete."); }
                catch (IOException ex) { Check(ex.Message.Contains("reset"), "Reset cancellation lost its diagnostic."); }
            }
            Check(!Directory.Exists(own.Directory) && File.ReadAllText(Path.Combine(other.Directory, "keep.txt")) == "foreign-task", "Real reset retained task data or removed another task.");
            Check((await Shell("test ! -e before.txt; printf recovered")).Result["stdout"]!.GetValue<string>() == "recovered", "Docker execution did not resume after reset.");
            Console.WriteLine("PASS: LiveResetInterruptsContainer (running sleep and queued call interrupted, temporary files removed, other task and main preserved, next Docker command succeeds)");

            var plugin = new Plugin();
            var bot = DispatchProxy.Create<IBotContext, ServiceProxy>();
            ((ServiceProxy)(object)bot).Call = (method, _) => method.Name == "IsAdmin" ? false : throw new NotSupportedException(method.Name);
            typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, bot);
            typeof(PluginBase<PlaygroundConfig>).GetProperty("Settings", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, config);
            typeof(Plugin).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, engine);
            var message = new MessageEvent { Platform = "test", InstanceId = "verification", MessageId = "1", Channel = Channel.Group("live"), Sender = new("live-check"), Segments = [] };
            var answer = await plugin.BareCommandAsync(message, "printf '{\"answer\":42}' | jq -r .answer", default);
            var bare = Plugin.BareTask(message);
            var command = engine.ListCommands(bare.Owner)["commands"]!.AsArray().Single()!["command_id"]!.GetValue<string>();
            var final = await engine.ReadCommandAsync(bare.Owner, command, 10000, default);
            Check(final.Result["exit_code"]!.GetValue<int>() == 0 && final.Result["stdout"]!.GetValue<string>() == "42\n", "Bare command did not return real shell output: " + answer);
            await plugin.BareCommandAsync(message, "reset", default);
            Console.WriteLine("PASS: LiveBareCommand (actual command handler, real Bash/jq pipeline and task reset, reply captured without sending a chat message)");

            var proxyFile = Path.Combine(root, "proxy.py");
            using (var source = typeof(Plugin).Assembly.GetManifestResourceStream("Playground.EgressProxy.py")!)
            using (var output = File.Create(proxyFile)) await source.CopyToAsync(output);
            var helper = Path.Combine(root, "upstream.py");
            var log = Path.Combine(root, "upstream.log");
            var secret = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(helper, """
                import base64, importlib.util, sys
                spec=importlib.util.spec_from_file_location('gateway', sys.argv[1])
                proxy=importlib.util.module_from_spec(spec); spec.loader.exec_module(proxy)
                expected='Basic '+base64.b64encode(('verify:'+sys.argv[3]).encode()).decode()
                class Handler(proxy.Proxy):
                    def forward(self,tunnel):
                        if self.headers.get('Proxy-Authorization') != expected:
                            self.send_error(407); return
                        with open(sys.argv[2],'a') as out: out.write(self.path+'\n')
                        super().forward(tunnel)
                with proxy.Server(('0.0.0.0',0),Handler) as server:
                    print(server.server_address[1],flush=True)
                    server.serve_forever()
                """);
            var start = new ProcessStartInfo("/usr/local/bin/python3") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-u", helper, proxyFile, log, secret }) start.ArgumentList.Add(argument);
            using var upstream = Process.Start(start)!;
            try
            {
                var port = int.Parse((await upstream.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
                config.UpstreamProxy = "http://verify:" + secret + "@host.docker.internal:" + port;
                var result = await Shell("test -z \"${PLAYGROUND_UPSTREAM_PROXY:-}\"; curl -fsS --max-time 30 https://pypi.org/simple/six/ >/dev/null; test \"$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 http://169.254.169.254/)\" = 403; printf upstream-ok");
                Check(result.Result["exit_code"]!.GetValue<int>() == 0 && result.Result["stdout"]!.GetValue<string>() == "upstream-ok" && File.ReadAllLines(log).Length > 0, "Real authenticated upstream tunnel failed: " + result.Result.ToJsonString());
                upstream.Kill(entireProcessTree: true); await upstream.WaitForExitAsync();
                var failed = await Shell("curl -fsS --max-time 30 https://pypi.org/simple/six/ >/dev/null");
                Check(failed.Result["exit_code"]!.GetValue<int>() != 0 && !failed.Result["timed_out"]!.GetValue<bool>(), "Failed upstream bypassed the proxy or hung.");
                Console.WriteLine("PASS: LiveUpstreamProxy (real authenticated HTTP CONNECT from Docker via host proxy, public HTTPS succeeds, metadata remains blocked, credentials absent from task, closed upstream fails without fallback)");
            }
            finally
            {
                config.UpstreamProxy = "";
                if (!upstream.HasExited) { upstream.Kill(entireProcessTree: true); await upstream.WaitForExitAsync(); }
            }
        }
        finally
        {
            await engine.ResetAsync("live-recovery", turn, default);
            await engine.ResetAsync("live-recovery", otherTurn, default);
        }
    }
}
