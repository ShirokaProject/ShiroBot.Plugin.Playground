using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class CleanupPerformanceChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    internal static void Run(string root)
    {
        CleanupScansCapacityOnceWhenSpaceIsAvailable(root);
        CapacityRecheckedAfterEviction(root);
    }

    private static void CleanupScansCapacityOnceWhenSpaceIsAvailable(string root)
    {
        var config = new PlaygroundConfig { ReserveMib = 16 };
        var queries = 0;
        double now = 100000;
        var data = Path.Combine(root, "cleanup-many-tasks");
        var store = new WorkspaceStore(Path.Combine(data, "storage"), Path.Combine(data, "state"), () => config, () => now,
            () => { queries++; return 1024L * 1024 * 1024; });
        store.Initialize();
        var permanent = Path.Combine(store.Permanent, "files", "keep.txt");
        File.WriteAllText(permanent, "permanent");
        var tasks = Enumerable.Range(0, 64).Select(index => store.Open("alice", index.ToString("x32"))).ToArray();
        queries = 0;
        Check(store.Cleanup().Count == 0 && queries == 1 && tasks.All(task => Directory.Exists(task.Directory)), "Available storage scanned once per task or removed a live task.");
        now += 86400;
        queries = 0;
        Check(store.Cleanup().Order().SequenceEqual(tasks.Select(task => task.Id).Order()) && queries == 1 &&
            tasks.All(task => !Directory.Exists(task.Directory)) && File.ReadAllText(permanent) == "permanent", "Expiry retained tasks, rescanned storage per task or removed permanent data.");
        Console.WriteLine("PASS: CleanupScansCapacityOnceWhenSpaceIsAvailable (64 tasks require one capacity scan; expiry batches before scan; no task removed with space available; permanent content retained)");
    }

    private static void CapacityRecheckedAfterEviction(string root)
    {
        var config = new PlaygroundConfig { ReserveMib = 16 };
        double now = 100000;
        var queries = 0;
        var pressure = false;
        Workspace? oldest = null;
        var data = Path.Combine(root, "cleanup-pressure");
        var store = new WorkspaceStore(Path.Combine(data, "storage"), Path.Combine(data, "state"), () => config, () => now,
            () => { queries++; return pressure && oldest is not null && Directory.Exists(oldest.Directory) ? 0 : 1024L * 1024 * 1024; });
        store.Initialize();
        oldest = store.Open("alice", new string('a', 32)); now++;
        var newer = store.Open("bob", new string('b', 32)); now++;
        var active = store.Open("carol", new string('c', 32));
        pressure = true;
        queries = 0;
        Check(store.Cleanup(exclude: active.Id).SequenceEqual(new[] { oldest.Id }) && queries == 2 && Directory.Exists(newer.Directory) && Directory.Exists(active.Directory),
            "Eviction did not recheck reclaimed space or deleted newer/active tasks unnecessarily.");
        // Capacity must be measured again on each call, not cached across commands.
        using (var file = File.Create(Path.Combine(store.Permanent, "files", "quota.bin"))) file.SetLength(config.StorageGib * 1024L * 1024 * 1024);
        try { store.Cleanup(exclude: active.Id); throw new Exception("A stale capacity cache hid quota exhaustion."); }
        catch (IOException) { }
        Check(Directory.Exists(active.Directory) && File.Exists(Path.Combine(store.Permanent, "files", "quota.bin")), "Quota failure removed active/permanent content.");
        Console.WriteLine("PASS: CapacityRecheckedAfterEviction (one LRU deletion frees space; capacity rechecked after deletion and next call; quota/active/permanent protections retained)");
    }
}
