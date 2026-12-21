using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

internal static class WorkspaceRetentionChecks
{
    internal static void Run(string root)
    {
        var settings = new PlaygroundConfig { ReserveMib = 16 };
        double now = 100000;
        var data = Path.Combine(root, "idle-retention");
        WorkspaceStore Store() => new(Path.Combine(data, "storage"), Path.Combine(data, "state"), () => settings, () => now, () => 1024L * 1024 * 1024);
        var store = Store();
        store.Initialize();
        var turn = new string('a', 32);
        var work = store.Open("alice", turn);
        var file = Path.Combine(work.Directory, "download.bin");
        File.WriteAllText(file, "downloaded-bytes");
        Directory.CreateDirectory(Path.Combine(work.Directory, ".packages"));
        File.WriteAllText(Path.Combine(work.Directory, ".packages", "package.py"), "dependency");
        now += 23 * 3600;
        store.Touch(work);
        now += 2 * 3600;
        store = Store(); // Retention survives plugin/host restart through persisted last_used.
        if (store.Cleanup().Count != 0 || store.Open("alice", turn).Replaced || File.ReadAllText(file) != "downloaded-bytes" ||
            File.ReadAllText(Path.Combine(work.Directory, ".packages", "package.py")) != "dependency")
            throw new Exception("Recently reused files/packages expired at their creation deadline or after restart.");
        now += 86400 - 1;
        if (store.Cleanup().Count != 0 || !Directory.Exists(work.Directory)) throw new Exception("Workspace expired before 24 idle hours.");
        now++;
        if (!store.Cleanup().SequenceEqual(new[] { work.Id }) || Directory.Exists(work.Directory)) throw new Exception("Workspace did not expire at 24 idle hours.");
        var reopened = store.Open("alice", turn);
        File.WriteAllText(Path.Combine(reopened.Directory, "old.txt"), "old");
        now += 86400;
        var replaced = store.Open("alice", turn);
        if (!replaced.Replaced || File.Exists(Path.Combine(replaced.Directory, "old.txt"))) throw new Exception("Opening an expired workspace retained stale files.");
        Console.WriteLine("PASS: WorkspaceIdleRetention (files/packages survive 25h age with recent use and restart; expire at exactly 24h idle, including reopen)");
    }
}
