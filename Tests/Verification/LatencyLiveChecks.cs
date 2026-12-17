using System.Diagnostics;
using System.Text.Json;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class LatencyLiveChecks
{
    private sealed class TimedProcess : IProcessRunner
    {
        private readonly ProcessRunner _inner = new();
        public List<object> Calls = [];
        public async Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct)
        {
            var started = Stopwatch.StartNew();
            try { return await _inner.RunAsync(command, arguments, input, timeoutSeconds, ct); }
            finally { Calls.Add(new { command = Path.GetFileName(command), operation = arguments.FirstOrDefault(), request = input is not null, milliseconds = started.Elapsed.TotalMilliseconds }); }
        }
    }

    internal static async Task RunAsync(string root, string[] args)
    {
        var config = new PlaygroundConfig { StoragePath = args[1], DiskImagePath = args[2], SandboxImage = args[3], StatePath = args[4],
            UpstreamProxy = Environment.GetEnvironmentVariable("PLAYGROUND_VERIFY_UPSTREAM") ?? "" };
        var process = new TimedProcess();
        await using var engine = new SandboxEngine(Path.Combine(root, "latency-engine"), () => config, process);
        var turn = Guid.NewGuid().ToString("N");
        try
        {
            await engine.StatusAsync(default);
            var cleanup = Stopwatch.StartNew();
            engine.Store.Cleanup();
            Console.WriteLine(JsonSerializer.Serialize(new { stage = "storage_cleanup", milliseconds = cleanup.Elapsed.TotalMilliseconds, records = engine.Store.Records().Count }));
            for (var index = 0; index < 4; index++)
            {
                process.Calls.Clear();
                var started = Stopwatch.StartNew();
                var result = await engine.ExecuteAsync("latency-verification", turn, "exec", "uname -a", [], null, 10, [], [], () => root, default);
                if (result.Result["exit_code"]!.GetValue<int>() != 0 || !result.Result["stdout"]!.GetValue<string>().StartsWith("Linux ")) throw new Exception(result.Result.ToJsonString());
                Console.WriteLine(JsonSerializer.Serialize(new { stage = index == 0 ? "cold_uname" : "warm_uname", milliseconds = started.Elapsed.TotalMilliseconds, docker = process.Calls }));
            }
            Console.WriteLine("PASS: LiveRepeatedUnameLatency (actual shared storage/state, uname exit 0, command and Docker phase timing, no chat delivery)");
        }
        finally { await engine.ResetAsync("latency-verification", turn, default); }
    }
}
