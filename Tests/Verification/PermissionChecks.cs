using ShiroBot.Plugin.Playground.Sandbox;

internal static class PermissionChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal static async Task RunAsync(string root)
    {
        var normal = SandboxIdentity.FromHost(1000, 1000);
        Check(normal == new SandboxIdentity(1000, 1000, false) && normal.DockerUser == "1000:1000", "Non-root host identity changed.");
        if (OperatingSystem.IsLinux())
        {
            var privileged = SandboxIdentity.FromHost(0, 0);
            Check(privileged == new SandboxIdentity(65532, 65532, true) && privileged.DockerUser == "65532:65532", "Root host was not mapped to a dedicated sandbox identity.");
            foreach (var (uid, gid) in new[] { (-1, 1000), (1000, 0), (0, -1) })
            {
                try { SandboxIdentity.FromHost(uid, gid); throw new Exception($"Unsafe identity accepted: {uid}:{gid}"); }
                catch (IOException) { }
            }
            var actual = await SandboxIdentity.ResolveAsync(new ProcessRunner(), default);
            if (actual.ManageOwnership)
            {
                await VerifyLinuxOwnershipAsync(root, actual);
                Console.WriteLine("PASS: SandboxPermissionsLinux (task/attachment ownership, read-only permanent files, writable environment migration without following symlinks)");
            }
        }
        Console.WriteLine("PASS: SandboxIdentity (root maps to dedicated non-root container user; unsafe identities rejected)");
    }

    private static async Task VerifyLinuxOwnershipAsync(string root, SandboxIdentity identity)
    {
        var data = Path.Combine(root, "identity");
        Directory.CreateDirectory(data);

        var work = Path.Combine(data, "work");
        var legacy = Path.Combine(work, "legacy");
        Directory.CreateDirectory(legacy);
        var legacyFile = Path.Combine(legacy, "old.txt");
        File.WriteAllText(legacyFile, "legacy");
        identity.PrepareDirectory(work, writable: true);
        Check(await StatAsync(work) == "65532:65532:700", "Task directory ownership/mode is wrong.");
        Check(await OwnershipAsync(legacy) == "0:0" && File.ReadAllText(legacyFile) == "legacy", "Task directory preparation recursed into task-controlled content.");

        var imported = Path.Combine(work, "input.txt");
        await using (var stream = new FileStream(imported, FileMode.CreateNew, FileAccess.Write))
        {
            await stream.WriteAsync("input"u8.ToArray());
            identity.SetAccess(stream.SafeFileHandle, writable: true);
        }
        Check(await StatAsync(imported) == "65532:65532:600", "Imported attachment permissions are wrong.");

        var env = Path.Combine(data, "env");
        var lib = Path.Combine(env, "lib");
        Directory.CreateDirectory(lib);
        var module = Path.Combine(lib, "module.py");
        File.WriteAllText(module, "value = 1\n");
        var outside = Path.Combine(data, "outside.txt");
        File.WriteAllText(outside, "outside");
        var link = Path.Combine(env, "escape");
        File.CreateSymbolicLink(link, outside);
        identity.PrepareWritableTree(env);
        Check(await StatAsync(env) == "65532:65532:700", "Permanent environment root permissions are wrong.");
        Check(await OwnershipAsync(lib) == "65532:65532" && await OwnershipAsync(module) == "65532:65532", "Legacy permanent environment tree was not migrated.");
        Check(await OwnershipAsync(link) == "65532:65532" && await OwnershipAsync(outside) == "0:0" && File.ReadAllText(outside) == "outside", "Permanent environment migration followed a symbolic link.");

        var permanent = Path.Combine(data, "permanent");
        Directory.CreateDirectory(permanent);
        identity.PrepareDirectory(permanent, writable: false);
        Check(await StatAsync(permanent) == "0:65532:750", "Permanent directory is not read-only for the sandbox group.");
        var uploaded = Path.Combine(permanent, "keep.txt");
        await using (var stream = new FileStream(uploaded, FileMode.CreateNew, FileAccess.Write))
        {
            await stream.WriteAsync("permanent"u8.ToArray());
            identity.SetAccess(stream.SafeFileHandle, writable: false);
        }
        Check(await StatAsync(uploaded) == "0:65532:640", "Permanent file permissions are wrong.");
    }

    private static async Task<string> StatAsync(string path)
    {
        var result = await new ProcessRunner().RunAsync("/usr/bin/stat", ["-c", "%u:%g:%a", path], null, 5, default);
        Check(result.ExitCode == 0, "stat failed: " + result.Error);
        return result.Output.Trim();
    }

    private static async Task<string> OwnershipAsync(string path)
    {
        var result = await new ProcessRunner().RunAsync("/usr/bin/stat", ["-c", "%u:%g", path], null, 5, default);
        Check(result.ExitCode == 0, "stat failed: " + result.Error);
        return result.Output.Trim();
    }
}
