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
        await VerifyAsync("network-fails", present: true, compatible: true, pullFails: false, networkFails: true);
        Console.WriteLine("PASS: ImagePreparation (one startup pull, commands reuse the cached image and containers, incompatible image/pull failure rejected before execution)");

        async Task VerifyAsync(string name, bool present, bool compatible, bool pullFails, bool networkFails = false)
        {
            var data = Path.Combine(root, "image-" + name);
            var config = new PlaygroundConfig { StoragePath = Path.Combine(data, "storage"), DiskImagePath = Path.Combine(data, "disk.sparsebundle") };
            Directory.CreateDirectory(config.DiskImagePath);
            var process = new ImageProcess(config.StoragePath, present, compatible, pullFails, networkFails);
            await using var engine = new SandboxEngine(data, () => config, process);
            var succeeded = false;
            try
            {
                await engine.CheckImageUpdateAsync(default);
                for (var i = 0; i < 2; i++)
                    await engine.ExecuteAsync("image-check", new string('e', 32), "run", "print(42)", [], null, 10, [], [], () => data, default);
                succeeded = true;
            }
            catch (IOException) when (!compatible || pullFails || networkFails) { }
            if (succeeded != (compatible && !pullFails && !networkFails) || process.Pulls != 1 || process.Runs != (succeeded ? 2 : 0) || process.Builds != 0)
                throw new Exception("Incorrect image preparation behavior: " + name);
            if (succeeded && (process.Proxies != 1 || process.RemovedProxies != 0 || process.RemovedNetworks != 0))
                throw new Exception("Warm calls did not reuse the gateway: " + name);
        }
    }

    private sealed class ImageProcess(string storage, bool present, bool compatible, bool pullFails, bool networkFails) : IProcessRunner
    {
        private bool _present = present;
        public int Pulls { get; private set; }
        public int Runs { get; private set; }
        public int Builds { get; private set; }
        public int Proxies { get; private set; }
        public int RemovedProxies { get; private set; }
        public int RemovedNetworks { get; private set; }
        public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> args, string? input, int timeoutSeconds, CancellationToken ct)
        {
            if (args.Count >= 2 && args[0] == "--host") args = args.Skip(2).ToArray();
            ProcessResult result = new(0, "", "");
            if (command == "/sbin/mount") result = new(0, "disk on " + storage + " (apfs)", "");
            else if (command == "/usr/bin/id") result = new(0, "1000", "");
            else if (args.Count > 1 && args[0] == "image" && args[1] == "inspect") result = _present ? new(0, "sha256:" + new string('a', 64) + (compatible ? " 2\n" : " 1\n"), "") : new(1, "", "missing");
            else if (args.FirstOrDefault() == "pull") { Pulls++; _present |= !pullFails; result = new(pullFails ? 1 : 0, "", pullFails ? "registry unavailable" : ""); }
            else if (args.FirstOrDefault() == "build") Builds++;
            else if (args.FirstOrDefault() == "inspect") result = new(0, "true\ntrue\n", "");
            else if (args.Count > 1 && args[0] == "network" && args[1] == "create")
            {
                if (!args.Contains("--internal") || !args.Contains("com.docker.network.bridge.gateway_mode_ipv4=isolated")) throw new Exception("Network lacks isolated gateway.");
                result = new(networkFails ? 1 : 0, "", "isolated mode unavailable");
            }
            else if (args.FirstOrDefault() == "create")
            {
                Proxies++;
                if (args.Count(arg => arg.StartsWith("type=bind,")) != 1 || !args.Any(arg => arg.EndsWith(",target=/sandbox_proxy.py,readonly")) ||
                    args.Any(arg => arg.Contains("target=/workspace") || arg.Contains("target=/permanent")) || !args.Contains("65534:65534") || !args.Contains("net.ipv4.ip_forward=0")) throw new Exception("Unsafe egress proxy arguments.");
            }
            else if (args.Count > 1 && args[0] == "rm" && args.Last().EndsWith("-egress")) RemovedProxies++;
            else if (args.Count > 1 && args[0] == "network" && args[1] == "rm") RemovedNetworks++;
            else if (args.FirstOrDefault() == "run")
            {
                if (!args.Contains("--network") || !args.Contains("HTTPS_PROXY=http://playground-egress:3128")) throw new Exception("Task bypasses egress isolation.");
                if (!args.Contains("PIP_INDEX_URL=https://pypi.tuna.tsinghua.edu.cn/simple")) throw new Exception("Task ignored configured pip index.");
                if (!args.Contains("--user") || args[Array.IndexOf(args.ToArray(), "--user") + 1] != "1000:1000") throw new Exception("Task ignored resolved non-root identity.");
                if (!args.Any(arg => arg.StartsWith("type=bind,source=" + Path.Combine(storage, "temporary") + Path.DirectorySeparatorChar, StringComparison.Ordinal) && arg.EndsWith(",target=/workspace", StringComparison.Ordinal)) ||
                    !args.Contains("type=bind,source=" + Path.Combine(storage, "permanent") + ",target=/permanent,readonly")) throw new Exception("Task mounts changed.");
            }
            else if (args.FirstOrDefault() == "exec" && input is not null)
            { Runs++; result = new(0, "{\"exit_code\":0,\"stdout\":\"42\\n\"}", ""); }
            return Task.FromResult(result);
        }
    }
}
