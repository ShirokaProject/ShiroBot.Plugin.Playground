using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class ImagePreparationChecks
{
    public static async Task RunAsync(string root)
    {
        await VerifyAsync("cached", present: true, compatible: true, pullFails: false);
        await VerifyAsync("missing", present: false, compatible: true, pullFails: false);
        await VerifyAsync("wrong-protocol", present: true, compatible: false, pullFails: false);
        await VerifyAsync("pull-fails", present: false, compatible: true, pullFails: true);
        Console.WriteLine("PASS: ImagePreparation (cached image works offline, missing image pulled once, incompatible image/pull failure rejected before execution)");

        async Task VerifyAsync(string name, bool present, bool compatible, bool pullFails)
        {
            var data = Path.Combine(root, "image-" + name);
            var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
            Directory.CreateDirectory(config.DiskImagePath);
            var process = new ImageProcess(config.StoragePath, present, compatible, pullFails);
            var engine = new SandboxEngine(data, () => config, process);
            var succeeded = false;
            try
            {
                for (var i = 0; i < 2; i++)
                    await engine.ExecuteAsync("image-check", new string('e', 32), "run", "print(42)", [], null, 10, [], [], () => data, default);
                succeeded = true;
            }
            catch (IOException) when (!compatible || pullFails) { }
            if (succeeded != (compatible && !pullFails) || process.Pulls != (present ? 0 : 1) || process.Runs != (succeeded ? 2 : 0) || process.Builds != 0)
                throw new Exception("Incorrect image preparation behavior: " + name);
        }
    }

    private sealed class ImageProcess(string storage, bool present, bool compatible, bool pullFails) : IProcessRunner
    {
        private bool _present = present;
        public int Pulls { get; private set; }
        public int Runs { get; private set; }
        public int Builds { get; private set; }
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> args, string? input, int timeoutSeconds, CancellationToken ct)
        {
            ProcessResult result = new(0, "", "");
            if (command == "/sbin/mount") result = new(0, "disk on " + storage + " (apfs)", "");
            else if (command == "/usr/bin/id") result = new(0, "1000", "");
            else if (args.Count > 1 && args[0] == "image" && args[1] == "inspect") result = _present ? new(0, compatible ? "1\n" : "2\n", "") : new(1, "", "missing");
            else if (args.FirstOrDefault() == "pull") { Pulls++; _present = !pullFails; result = new(pullFails ? 1 : 0, "", pullFails ? "registry unavailable" : ""); }
            else if (args.FirstOrDefault() == "build") Builds++;
            else if (args.FirstOrDefault() == "run") { Runs++; result = new(0, "{\"exit_code\":0,\"stdout\":\"42\\n\"}", ""); }
            return Task.FromResult(result);
        }
    }
}
