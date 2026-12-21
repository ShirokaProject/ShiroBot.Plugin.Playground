using System.Xml.Linq;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class StorageLiveChecks
{
    internal static async Task RunAsync(string root)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("APFS storage acceptance requires macOS.");
        var config = new PlaygroundConfig { StoragePath = Path.Combine(root, "apfs-storage"), DiskImagePath = Path.Combine(root, "apfs.sparsebundle"),
            StatePath = Path.Combine(root, "apfs-state"), StorageGib = 1, MaxConcurrentCommands = 1 };
        var runner = new ProcessRunner();
        long Capacity() => long.Parse(((XElement)XDocument.Load(Path.Combine(config.DiskImagePath, "Info.plist"))
            .Descendants("key").Single(key => key.Value == "size").NextNode!).Value);
        var engine = new SandboxEngine(Path.Combine(root, "apfs-engine"), () => config);
        try
        {
            await engine.StatusAsync(default);
            var keep = Path.Combine(engine.Store.Permanent, "files", "keep.txt");
            File.WriteAllText(keep, "permanent-bytes");
            config.StorageGib = 2;
            await engine.ApplyResourcesAsync(config, default);
            var status = await engine.StatusAsync(default);
            var grownCapacity = Capacity(); // hdiutil may add a small partition-map trailer.
            if (status["pending_disk_growth_gib"]!.GetValue<int>() != 0 || status["resource_update_error"] is not null ||
                grownCapacity < 2 * 1073741824L || grownCapacity > 2 * 1073741824L + 1048576 || new DriveInfo(config.StoragePath).TotalSize < 1900L * 1024 * 1024 || File.ReadAllText(keep) != "permanent-bytes")
                throw new Exception($"Actual APFS growth failed (image={Capacity()}, filesystem={new DriveInfo(config.StoragePath).TotalSize}, bytes={File.ReadAllText(keep)}): " + status.ToJsonString());
            config.StorageGib = 1;
            await engine.ApplyResourcesAsync(config, default);
            if (Capacity() != grownCapacity || File.ReadAllText(keep) != "permanent-bytes") throw new Exception("Quota reduction shrank the image or changed permanent bytes.");
            Console.WriteLine("PASS: LiveApfsGrowth (separate disposable APFS image grows 1→2 GiB, filesystem capacity verified after remount, lower quota leaves image and permanent bytes intact)");
        }
        finally
        {
            await engine.DisposeAsync();
            var result = await runner.RunAsync("/usr/bin/hdiutil", ["detach", config.StoragePath], null, 30, default);
            if (result.ExitCode != 0) throw new IOException("Test image could not be detached: " + result.Error);
        }
    }
}
