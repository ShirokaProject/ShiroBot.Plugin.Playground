using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Sandbox;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
var temporary = Path.GetTempPath();
if (OperatingSystem.IsMacOS() && temporary.StartsWith("/var/", StringComparison.Ordinal)) temporary = "/private" + temporary;
var local = Path.Combine(temporary, "playground-verification-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(local);
try
{
    if (args.Contains("--recovery-live")) { await RecoveryLiveChecks.RunAsync(local, args); return; }
    if (args.Contains("--resident-live")) { await ResidentLiveChecks.RunAsync(local, args); return; }
    if (args.Contains("--latency-live")) { await LatencyLiveChecks.RunAsync(local, args); return; }
    if (args.Contains("--commands-live")) { await CommandSessionLiveChecks.RunAsync(local, args); return; }
    if (args.Contains("--storage-live")) { await StorageLiveChecks.RunAsync(local); return; }
    if (args.Contains("--cpu-precision")) { await CommandSessionChecks.CpuPrecisionAsync(local); return; }
    if (args.Contains("--workspace-reuse")) { WorkspaceRetentionChecks.Run(local); await CommandSessionChecks.WorkspaceReuseAcrossMessagesAsync(local); return; }
    await ServiceContractChecks.RunAsync();
    await PermissionChecks.RunAsync(local);
    await ImagePreparationChecks.RunAsync(local);
    await RecoveryCommandChecks.RunAsync(local);
    await ResidentContainerChecks.RunAsync(local);
    await CommandSessionChecks.RunAsync(local);
    CleanupPerformanceChecks.Run(local);
    WorkspaceRetentionChecks.Run(local);
    // Use an injected clock/free-space source to exercise eviction without filling any real disk.
    var settings = new PlaygroundConfig { ReserveMib = 16 };
    double now = 100000;
    long free = 1024L * 1024 * 1024;
    var store = new WorkspaceStore(Path.Combine(local, "storage"), Path.Combine(local, "state"), () => settings, () => now, () => free);
    store.Initialize();
    var permanent = Path.Combine(store.Permanent, "files", "keep.txt");
    File.WriteAllText(permanent, "permanent");
    var old = store.Open("alice", new string('a', 32));
    Directory.CreateDirectory(Path.Combine(old.Directory, ".packages"));
    File.WriteAllText(Path.Combine(old.Directory, ".packages", "package.py"), "temporary");
    now += 86400;
    Check(store.Cleanup().SequenceEqual(new[] { old.Id }) && !Directory.Exists(old.Directory) && File.ReadAllText(permanent) == "permanent", "Expired task/packages cleanup affected permanent content.");
    Console.WriteLine("PASS: ExpiryPreservesPermanent (24-hour task/package expiry)");
    var first = store.Open("alice", new string('b', 32)); now++;
    var second = store.Open("bob", new string('c', 32));
    free = 0;
    try { store.Cleanup(exclude: second.Id); throw new Exception("Full storage was accepted."); }
    catch (IOException) { }
    Check(!Directory.Exists(first.Directory) && Directory.Exists(second.Directory) && File.ReadAllText(permanent) == "permanent", "Space eviction removed active/permanent data or kept the old task.");
    free = 1024L * 1024 * 1024;
    foreach (var path in new[] { "../keep.txt", "/etc/passwd", ".packages/package.py", "a/../b" })
    {
        try { WorkspaceStore.SafePath(second.Directory, path); throw new Exception("Unsafe path accepted."); }
        catch (ArgumentException) { }
    }
    File.CreateSymbolicLink(Path.Combine(second.Directory, "escape"), permanent);
    try { WorkspaceStore.SafePath(second.Directory, "escape", true); throw new Exception("Symlink accepted."); }
    catch (ArgumentException) { }
    store.Remove(second.Id);
    Check(File.ReadAllText(permanent) == "permanent", "Task deletion followed a symlink.");
    Console.WriteLine("PASS: EvictionAndPaths (full storage, active-task exclusion, traversal and symlink rejection)");
    if (!OperatingSystem.IsWindows())
    {
        var locked = store.Open("restricted", new string('e', 32));
        var hidden = Path.Combine(locked.Directory, "locked");
        Directory.CreateDirectory(hidden);
        File.WriteAllBytes(Path.Combine(hidden, "payload"), new byte[4096]);
        File.SetUnixFileMode(hidden, UnixFileMode.None);
        Check(store.UsedBytes() >= 4096, "Unreadable task hid bytes from the shared quota.");
        var other = store.Open("other", new string('f', 32));
        Check(Directory.Exists(other.Directory) && File.ReadAllText(permanent) == "permanent", "Restricted task blocked another user or changed permanent files.");
        store.Remove(locked.Id);
        Console.WriteLine("PASS: RestrictedTaskAccounting (chmod 000 cannot break other users or hide task bytes from quota)");
    }

    if (!args.Contains("--live")) return;
    var config = new PlaygroundConfig { StoragePath = args[1], DiskImagePath = args[2], StatePath = Path.Combine(local, "live-state"), MaxConcurrentCommands = 1 };
    if (args.Length > 3) config.SandboxImage = args[3];
    var engine = new SandboxEngine(Path.Combine(local, "engine"), () => config);
    var turn = Guid.NewGuid().ToString("N");
    var environment = "verify_" + Guid.NewGuid().ToString("N")[..12];
    string Snapshots() { var path = Path.Combine(local, "snapshots"); Directory.CreateDirectory(path); return path; }
    async Task<RunResult> Run(string code, IReadOnlyList<InputFile>? inputs = null, IReadOnlyList<string>? outputs = null, string? env = null, int timeout = 120, string? task = null)
    {
        var result = await engine.ExecuteAsync("verification", task ?? turn, "run", code, [], env, timeout, inputs ?? [], outputs ?? [], Snapshots, default);
        Check(result.Result["exit_code"]!.GetValue<int>() == 0, result.Result.ToJsonString());
        return result;
    }
    try
    {
        var status = await engine.StatusAsync(default);
        Check(status["storage_gib"]!.GetValue<int>() == 20 && status["cpu_cores"]!.GetValue<double>() == 2 && status["memory_mib"]!.GetValue<int>() == 1536, "Wrong sandbox resource budget.");
        Check(status["container_user"]!.GetValue<string>() != "0:0", "Sandbox runs as root.");
        await Run("""
            from pathlib import Path
            import errno, os
            assert os.getuid() != 0 and os.geteuid() != 0
            assert Path('/sys/fs/cgroup/memory.max').read_text().strip() == str(1344*1024*1024)
            assert Path('/sys/fs/cgroup/memory.swap.max').read_text().strip() == '0'
            quota, period = map(int, Path('/sys/fs/cgroup/cpu.max').read_text().split())
            assert quota / period == 1.75
            assert Path('/sys/fs/cgroup/pids.max').read_text().strip() == '128'
            for path in ['/permanent/files/cannot-write.txt', '/cannot-write.txt']:
                try: Path(path).write_text('no')
                except OSError as e: assert e.errno in [errno.EROFS, errno.EACCES]
                else: raise AssertionError('writable protected path')
            assert not Path('/var/run/docker.sock').exists()
            print('limits-ok')
            """);
        Console.WriteLine("PASS: ContainerLimits (2 CPU, 1536 MiB, no swap, 128 PIDs, read-only permanent/root, no Docker socket)");
        var input = Path.Combine(local, "input.csv");
        File.WriteAllText(input, "x,y\n1,2\n");
        var files = await Run("""
            from pathlib import Path
            import wave, base64
            assert Path('input.csv').read_text() == 'x,y\n1,2\n'
            Path('output.csv').write_text('sum\n3\n')
            Path('plot.png').write_bytes(base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII='))
            with wave.open('tone.wav','wb') as w:
                w.setnchannels(1); w.setsampwidth(2); w.setframerate(16000); w.writeframes(b'\x00\x00'*160)
            """, [new("input.csv", input, new FileInfo(input).Length)], ["output.csv", "plot.png", "tone.wav"]);
        Check(files.Files.Count == 3 && File.ReadAllText(files.Files[0].Path) == "sum\n3\n" && files.Files[1].Mime == "image/png" && files.Files[2].Mime == "audio/wav", "File output snapshots failed.");
        var pip = await engine.ExecuteAsync("verification", turn, "install", null, ["humanize==4.14.0"], null, 240, [], [], Snapshots, default);
        Check(pip.Result["exit_code"]!.GetValue<int>() == 0, pip.Result.ToJsonString());
        await Run("import humanize; assert humanize.intcomma(12345) == '12,345'; print('temporary-pip-ok')");
        await Run("from pathlib import Path; assert not Path('input.csv').exists(); import importlib.util; assert importlib.util.find_spec('humanize') is None", task: new string('d', 32));
        Console.WriteLine("PASS: FilesAndTemporaryPackages (real CSV/image/audio snapshots, pip reused in same task, separate-task isolation)");
        var failed = await engine.ExecuteAsync("verification", turn, "exec", "printf partial > partial.txt; printf 'script failed\\n' >&2; exit 23", [], null, 10, [],
            ["partial.txt", "not-created.txt"], Snapshots, default);
        Check(failed.Result["exit_code"]!.GetValue<int>() == 23 && failed.Result["stderr"]!.GetValue<string>() == "script failed\n" &&
            !failed.Result["timed_out"]!.GetValue<bool>() && failed.Result["missing_output_files"]!.AsArray().Single()!.GetValue<string>() == "not-created.txt" &&
            failed.Files.Count == 1 && File.ReadAllText(failed.Files[0].Path) == "partial", "Missing output masked the original script failure or discarded an existing output.");
        Console.WriteLine("PASS: FailedScriptPreservesDiagnostics (exit code, stderr, partial attachment and missing output list)");
        async Task<RunResult> Shell(string command, IReadOnlyList<string>? outputs = null, string? cwd = null, string? env = null)
        {
            var result = await engine.ExecuteAsync("verification", turn, "exec", command, [], env, 120, [], outputs ?? [], Snapshots, default, cwd);
            Check(result.Result["exit_code"]!.GetValue<int>() == 0, result.Result.ToJsonString());
            return result;
        }
        var shellFiles = await Shell("""
            set -eu
            mkdir -p nested
            node -e 'console.log(6*7)' | jq -R '{answer:tonumber}' > nested/answer.json
            ffmpeg -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=0.1 nested/tone.mp3
            zip -q nested/results.zip output.csv nested/answer.json
            curl -fsS --max-time 30 https://pypi.org/simple/six/ > nested/public.html
            npm install --no-audit --no-fund --ignore-scripts is-number@7.0.0
            """, ["nested/answer.json", "nested/tone.mp3", "nested/results.zip"]);
        Check(shellFiles.Files.Count == 3 && JsonNode.Parse(File.ReadAllText(shellFiles.Files[0].Path))!["answer"]!.GetValue<int>() == 42 &&
            shellFiles.Files[1].Mime == "audio/mpeg" && File.ReadAllBytes(shellFiles.Files[2].Path).AsSpan(0, 2).SequenceEqual("PK"u8), "Shell output snapshots failed.");
        var nested = await Shell("node -e \"if (!require('is-number')(42)) process.exit(1)\"; python -c \"import humanize; print(humanize.intcomma(12345))\"", cwd: "nested");
        Check(nested.Result["working_directory"]!.GetValue<string>() == "nested" && nested.Result["stdout"]!.GetValue<string>() == "12,345\n", "Shell/Python dependencies or workdir not shared.");
        foreach (var invalid in new[] { "../", "/tmp", "missing-directory" })
        {
            try { await Shell("true", cwd: invalid); throw new Exception("Invalid workdir accepted: " + invalid); }
            catch (ArgumentException) { }
        }
        var pipe = await engine.ExecuteAsync("verification", turn, "exec", "false | cat", [], null, 10, [], [], Snapshots, default);
        Check(pipe.Result["exit_code"]!.GetValue<int>() != 0, "Pipeline failure was hidden.");
        Console.WriteLine("PASS: ShellFilesWorkdirAndDependencies (Node/jq/ffmpeg/zip, root-relative snapshots, shared Python/npm packages, validated cwd and pipefail)");
        await Run("""
            import socket, urllib.request, urllib.error
            for url in ['http://127.0.0.1/', 'http://10.0.0.1/', 'http://169.254.169.254/', 'http://host.docker.internal/', 'https://192.168.1.1/']:
                try: urllib.request.urlopen(url,timeout=3)
                except urllib.error.HTTPError as e: assert e.code == 403, (url,str(e))
                except urllib.error.URLError as e: assert '403' in str(e), (url,str(e))
                else: raise AssertionError('private destination allowed: '+url)
            for host in ['1.1.1.1','10.0.0.1','host.docker.internal']:
                try: socket.create_connection((host,443),timeout=2)
                except OSError: pass
                else: raise AssertionError('direct connection allowed: '+host)
            """);
        var shellTimeout = await engine.ExecuteAsync("verification", turn, "exec", "sleep 300 & wait", [], null, 1, [], [], Snapshots, default);
        Check(shellTimeout.Result["timed_out"]!.GetValue<bool>() && shellTimeout.Result["exit_code"]!.GetValue<int>() != 0, "Shell children did not time out.");
        Console.WriteLine("PASS: ShellTimeoutAndEgress (public HTTPS works, host/private/metadata blocked through proxy, direct bypass blocked, shell process-tree timeout)");
        await engine.MaintainEnvironmentAsync(environment, ["six==1.17.0"], true, default);
        await engine.MaintainEnvironmentAsync(environment, ["packaging==25.0"], false, default);
        await Run("import six, packaging; assert six.__version__ == '1.17.0'; assert packaging.__version__ == '25.0'; print('permanent-pip-ok')", env: environment);
        await Run("import sys; assert sys.prefix == '/permanent/envs/main'", env: "main");
        var selected = await Shell("python -c 'import sys; print(sys.prefix)'", env: "main");
        Check(selected.Result["stdout"]!.GetValue<string>() == "/permanent/envs/main\n", "Shell ignored selected permanent Python environment.");
        var timeout = await engine.ExecuteAsync("verification", turn, "run", "import subprocess,time; subprocess.Popen(['python','-c','import time;time.sleep(300)']); time.sleep(300)", [], null, 1, [], [], Snapshots, default);
        Check(timeout.Result["timed_out"]!.GetValue<bool>(), "Long-running subprocesses did not time out.");
        await engine.ResetAsync("verification", turn, default);
        await Run("from pathlib import Path; import importlib.util; assert not Path('output.csv').exists(); assert importlib.util.find_spec('humanize') is None", env: environment);
        Check(Directory.Exists(Path.Combine(engine.Store.Permanent, "envs", "main")) && Directory.Exists(Path.Combine(engine.Store.Permanent, "envs", environment)), "Reset deleted a permanent environment.");
        Console.WriteLine("PASS: PermanentEnvironmentAndTimeout (create/install/use, existing main environment, process-tree termination, reset preserves permanent)");
    }
    finally
    {
        await engine.ResetAsync("verification", turn, default);
        await engine.ResetAsync("verification", new string('d', 32), default);
        var createdEnvironment = Path.Combine(engine.Store.Permanent, "envs", environment);
        if (Directory.Exists(createdEnvironment)) Directory.Delete(createdEnvironment, true);
    }
}
finally { Directory.Delete(local, true); }
