using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record InputFile(string Name, string Path, long Bytes);
internal sealed record OutputFile(string Name, string Path, string Mime);
internal sealed record RunResult(JsonObject Result, IReadOnlyList<OutputFile> Files);

/// <summary>Reuses one bounded task container until idle; only its own task is mounted writable.</summary>
internal sealed partial class SandboxEngine : IAsyncDisposable
{
    private readonly Func<PlaygroundConfig> _config;
    private readonly SandboxEngine? _parent;
    private readonly IProcessRunner _process;
    private readonly SemaphoreSlim _slot = new(1);
    private readonly Lock _operationsGate = new();
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _operations = new();
    private readonly HashSet<string> _resetting = [];
    private readonly TimeSpan _queueTimeout;
    private readonly string _data;
    private readonly string _owner;
    private readonly DockerConnection _docker;
    private readonly bool _usesDiskImage;
    private SandboxIdentity? _identity;
    private SandboxIdentity Identity => _parent?._identity ?? _identity ?? throw new IOException("沙盒身份尚未初始化。");
    private bool _storageReady;
    private int _executing;
    private bool _runtimePrepared;
    private bool _imageReady;
    private string? _executionImage;
    private string RuntimeImage => Volatile.Read(ref _executionImage) ?? _config().SandboxImage;
    private readonly SemaphoreSlim _storageGate = new(1);
    public WorkspaceStore Store { get; }

    internal SandboxEngine(string data, Func<PlaygroundConfig> config, IProcessRunner? process = null, TimeSpan? queueTimeout = null, TimeProvider? time = null,
        SandboxEngine? parent = null)
    {
        _config = config;
        _parent = parent;
        _process = process ?? new ProcessRunner();
        _queueTimeout = queueTimeout ?? TimeSpan.FromSeconds(15);
        _time = time ?? TimeProvider.System;
        _data = Path.GetFullPath(data);
        var settings = config();
        settings.Validate(worker: parent is not null);
        _docker = parent?._docker ?? DockerHost.Discover(settings.DockerPath);
        _usesDiskImage = parent?._usesDiskImage ?? (OperatingSystem.IsMacOS() &&
            (!string.IsNullOrWhiteSpace(settings.DiskImagePath) || Directory.Exists(DiskImage()) || File.Exists(DiskImage())));
        Store = parent?.Store ?? new(string.IsNullOrWhiteSpace(settings.StoragePath) ? Path.Combine(_data, "storage") : settings.StoragePath,
            string.IsNullOrWhiteSpace(settings.StatePath) ? Path.Combine(_data, "state") : settings.StatePath, config);
        _owner = parent?._owner ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_data)))[..16].ToLowerInvariant();
        _isWorker = parent is not null;
        if (_isWorker) { _storageReady = true; _runtimePrepared = true; }
        else InitializeCommandPool();
    }

    private async Task EnterAsync(CancellationToken ct)
    {
        if (!await _slot.WaitAsync(_queueTimeout, ct).ConfigureAwait(false))
            throw new IOException("沙盒繁忙，排队已超时。请稍后重试或查询正在运行的命令；不要因此重置任务。");
    }

    private async Task<ProcessResult> DockerAsync(IReadOnlyList<string> arguments, int timeout, CancellationToken ct, string? input = null, bool check = true)
    {
        if (_docker.Host is { } host) arguments = ["--host", host, .. arguments];
        var result = input is not null && _progress.Value is not null && _process is IStreamingProcessRunner streaming
            ? await streaming.RunStreamingAsync(_docker.Executable, arguments, input, timeout, ct, StreamProgress).ConfigureAwait(false)
            : await _process.RunAsync(_docker.Executable, arguments, input, timeout, ct).ConfigureAwait(false);
        if (check && result.ExitCode != 0) throw new IOException("Docker 执行失败：" + result.Error[^Math.Min(result.Error.Length, 1500)..]);
        return result;
    }

    private async Task StorageAsync(CancellationToken ct)
    {
        if (_parent is not null) { await _parent.StorageAsync(ct).ConfigureAwait(false); return; }
        if (_storageReady) return;
        await _storageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
        if (_storageReady) return;
        Directory.CreateDirectory(_data);
        if (_usesDiskImage)
        {
            var image = string.IsNullOrWhiteSpace(_config().DiskImagePath) ? Path.Combine(_data, "storage.sparsebundle") : Path.GetFullPath(_config().DiskImagePath);
            if (!Directory.Exists(image) && !File.Exists(image))
            {
                if (Directory.Exists(Store.Root) && Directory.EnumerateFileSystemEntries(Store.Root).Any()) throw new IOException("存储目录已有数据但磁盘映像不存在，不能覆盖。请配置现有磁盘映像路径。");
                var created = await _process.RunAsync("/usr/bin/hdiutil", ["create", "-size", _config().StorageGib + "g", "-type", "SPARSEBUNDLE", "-fs", "APFS", "-volname", "ShiroBotPlayground", image], null, 60, ct).ConfigureAwait(false);
                if (created.ExitCode != 0) throw new IOException("创建沙盒磁盘失败：" + created.Error);
            }
            Directory.CreateDirectory(Store.Root);
            var mounts = await _process.RunAsync("/sbin/mount", [], null, 10, ct).ConfigureAwait(false);
            if (!mounts.Output.Contains(" on " + Store.Root + " (", StringComparison.Ordinal))
            {
                var attached = await _process.RunAsync("/usr/bin/hdiutil", ["attach", image, "-mountpoint", Store.Root, "-nobrowse", "-owners", "on"], null, 30, ct).ConfigureAwait(false);
                if (attached.ExitCode != 0) throw new IOException("挂载沙盒磁盘失败：" + attached.Error);
            }
        }
        _identity = await SandboxIdentity.ResolveAsync(_process, ct).ConfigureAwait(false);
        Store.Initialize();
        _identity.PrepareDirectory(Store.Permanent, writable: false);
        foreach (var folder in new[] { "files", "envs", "packages" })
            _identity.PrepareDirectory(Path.Combine(Store.Permanent, folder), writable: false);
        _storageReady = true;
        if (_usesDiskImage && File.Exists(Path.Combine(DiskImage(), "Info.plist")) && _pendingDiskGiB == 0 &&
            DiskCapacity() < _config().StorageGib * 1073741824L) _pendingDiskGiB = _config().StorageGib;
        }
        finally { _storageGate.Release(); }
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        await StorageAsync(ct).ConfigureAwait(false);
        if (_runtimePrepared) return;
        var stale = await DockerAsync(["ps", "-aq", "--filter", "label=uk.greepar.playground.owner=" + _owner], 15, ct).ConfigureAwait(false);
        foreach (var id in stale.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (Regex.IsMatch(id, "^[a-f0-9]{12,64}$")) await DockerAsync(["rm", "-f", id], 20, ct).ConfigureAwait(false);
        var networks = await DockerAsync(["network", "ls", "-q", "--filter", "label=uk.greepar.playground.owner=" + _owner], 15, ct).ConfigureAwait(false);
        foreach (var id in networks.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (Regex.IsMatch(id, "^[a-f0-9]{12,64}$")) await DockerAsync(["network", "rm", id], 20, ct).ConfigureAwait(false);
        _runtimePrepared = true;
    }

    internal static IReadOnlyList<string> Packages(IEnumerable<string> packages)
    {
        var result = packages.ToArray();
        if (result.Length is < 1 or > 30 || result.Any(package => package.Length > 200 || !Regex.IsMatch(package, @"^[A-Za-z0-9][A-Za-z0-9_.\[\],<>=!~+; -]*$")))
            throw new ArgumentException("请输入 pip 包名和版本；不接受命令选项、本地路径或 URL。");
        return result;
    }

    internal static void EnvironmentName(string name)
    {
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,64}$") || name == "default") throw new ArgumentException("环境名称只能含字母、数字、下划线和短横线，且不能是 default。");
    }

    private string Python(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment) || environment == "default") return "/usr/local/bin/python";
        EnvironmentName(environment);
        var root = Path.Combine(Store.Permanent, "envs", environment);
        WorkspaceStore.RejectLinks(root);
        if (!Directory.Exists(root)) throw new ArgumentException("永久环境不存在，请先在 Playground 管理页创建。");
        return "/permanent/envs/" + environment + "/bin/python";
    }

    private List<string> BaseContainerArguments(string name, string taskId, int tempMib = 64)
    {
        var config = _config();
        var arguments = new List<string> {
            "run", "--rm", "--name", name, "--label", "uk.greepar.playground.owner=" + _owner,
            "--label", "uk.greepar.playground.task=" + taskId,
            "--cpus", DockerCpuArgument(config.CpuCores), "--memory", config.MemoryMib + "m", "--memory-swap", config.MemoryMib + "m",
            "--pids-limit", "128", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--init", "--user", Identity.DockerUser,
            "--tmpfs", $"/tmp:rw,nosuid,nodev,size={tempMib}m", "--log-driver", "none" };
        if (!string.IsNullOrWhiteSpace(config.PipIndexUrl))
            arguments.AddRange(["--env", "PIP_INDEX_URL=" + config.PipIndexUrl.Trim()]);
        return arguments;
    }

    internal async Task<RunResult> ExecuteAsync(string owner, string turn, string action, string? code, IReadOnlyList<string> packages,
        string? environment, int timeoutSeconds, IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshotDirectory, CancellationToken ct,
        string? workingDirectory = null)
    {
        if (!_isWorker)
            return await ExecuteManagedAsync(owner, turn, action, code, packages, environment, timeoutSeconds, inputs, outputs, snapshotDirectory, ct, workingDirectory).ConfigureAwait(false);
        var id = WorkspaceStore.TaskId(owner, turn);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_operationsGate)
        {
            if (_resetting.Contains(id)) throw new IOException("当前任务正在重置，请稍后重试。");
            if (!_operations.TryGetValue(id, out var operations)) _operations[id] = operations = [];
            operations.Add(stop);
        }
        try
        {
            return await ExecuteCoreAsync(owner, turn, action, code, packages, environment, timeoutSeconds, inputs, outputs,
                snapshotDirectory, stop.Token, workingDirectory).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested)
        { throw new IOException("当前任务已被 reset 中止，请在重置完成后重新执行。"); }
        finally
        {
            lock (_operationsGate)
            {
                _operations[id].Remove(stop);
                if (_operations[id].Count == 0) _operations.Remove(id);
            }
        }
    }

    private async Task<RunResult> ExecuteCoreAsync(string owner, string turn, string action, string? code, IReadOnlyList<string> packages,
        string? environment, int timeoutSeconds, IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshotDirectory, CancellationToken ct,
        string? workingDirectory)
    {
        if (action is not ("run" or "exec" or "install")) throw new ArgumentException("未知的执行类型。");
        if (action is "run" or "exec" && (string.IsNullOrWhiteSpace(code) || code.Length > 200000)) throw new ArgumentException("脚本应包含 1–200000 个字符。");
        if (action == "install") Packages(packages);
        if (inputs.Count > 16 || outputs.Count > 16) throw new ArgumentException("一次最多传递 16 个文件。");
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            await PrepareAsync(ct).ConfigureAwait(false);
            if (_executing == 0)
                await BeforeWorkspaceAsync(WorkspaceStore.TaskId(owner, turn), ct).ConfigureAwait(false);
            else if (_residentUnusable || _workerTask != WorkspaceStore.TaskId(owner, turn))
                throw new IOException("执行容器正在回收，请稍后重试。");
            long required = action == "install" ? 64L * 1024 * 1024 : 0;
            foreach (var input in inputs)
            {
                var source = new FileInfo(input.Path);
                if (!Path.IsPathFullyQualified(input.Path) || !source.Exists || source.Length > _config().MaxFileMib * 1024L * 1024) throw new ArgumentException("输入文件不存在或超过传输限制。");
                required += source.Length;
            }
            var work = Store.Open(owner, turn, required, inUse: _executing > 0);
            if (work.Replaced && _workerTask == work.Id)
            {
                _residentUnusable = true;
                await CloseResidentAsync().ConfigureAwait(false);
            }
            try
            {
                Identity.PrepareDirectory(work.Directory, writable: true);
                var imported = new JsonArray();
                foreach (var input in inputs)
                {
                    var filename = Path.GetFileName(input.Name.Replace('\\', '/'));
                    filename = new string(filename.Where(ch => !char.IsControl(ch)).Take(120).ToArray());
                    var destination = WorkspaceStore.SafePath(work.Directory, filename);
                    // Repeating the same file in later calls is harmless; never overwrite a task result.
                    if (File.Exists(destination))
                    {
                        var extension = Path.GetExtension(filename);
                        filename = Path.GetFileNameWithoutExtension(filename) + "-" + Guid.NewGuid().ToString("N")[..6] + extension;
                        destination = WorkspaceStore.SafePath(work.Directory, filename);
                    }
                    await CopyBoundedAsync(input.Path, destination, ct, import: true).ConfigureAwait(false);
                    imported.Add(new JsonObject { ["name"] = input.Name, ["path"] = filename });
                }
                var request = new JsonObject { ["action"] = action, ["python"] = Python(environment), ["timeout"] = Math.Clamp(timeoutSeconds, 1, _config().TimeoutSeconds), ["stream"] = _progress.Value is not null };
                if (action is "run" or "exec") request["code"] = code;
                else request["packages"] = new JsonArray(packages.Select(package => (JsonNode?)JsonValue.Create(package)).ToArray());
                if (action == "exec")
                {
                    var relative = string.IsNullOrWhiteSpace(workingDirectory) ? "." : workingDirectory;
                    var directory = relative == "." ? work.Directory : WorkspaceStore.SafePath(work.Directory, relative);
                    if (!Directory.Exists(directory)) throw new ArgumentException("工作目录不存在，请先在任务中创建。");
                    request["working_directory"] = relative;
                }
                JsonObject content;
                var token = Guid.NewGuid().ToString("N");
                try
                {
                    var name = _executing == 0 ? await ResidentContainerAsync(work, ct).ConfigureAwait(false) : _worker!;
                    // Serialize mount changes and file transfers, but let independent execs overlap.
                    _executing++;
                    _slot.Release();
                    ProcessResult result;
                    try
                    {
                        result = await DockerAsync(["exec", "-i", name, "/usr/local/bin/python", "/sandbox_runner.py", token],
                            request["timeout"]!.GetValue<int>() + 30, ct, request.ToJsonString()).ConfigureAwait(false);
                    }
                    finally
                    {
                        await _slot.WaitAsync().ConfigureAwait(false);
                        _executing--;
                    }
                    content = JsonNode.Parse(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "") as JsonObject ?? throw new IOException("沙盒返回了无效的执行结果。");
                    if (_executing == 0 && (_residentUnusable || _config().ContainerIdleSeconds == 0))
                        await CloseResidentAsync().ConfigureAwait(false);
                    else _lastActivity = _time.GetUtcNow();
                }
                catch
                {
                    if (_executing == 0) await CloseResidentAsync().ConfigureAwait(false);
                    else
                    {
                        try
                        {
                            await DockerAsync(["exec", _worker!, "/usr/local/bin/python", "/sandbox_runner.py", "--cancel", token],
                                8, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch { _residentUnusable = true; throw; }
                    }
                    throw;
                }
                content["files"] = JsonSerializer.SerializeToNode(Store.Files(work), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
                content["workspace_id"] = work.Id;
                content["retention_hours"] = _config().RetentionHours;
                content["inputs"] = imported;
                var exported = new List<OutputFile>();
                var missing = new JsonArray();
                foreach (var relative in outputs.Distinct(StringComparer.Ordinal))
                {
                    var source = WorkspaceStore.SafePath(work.Directory, relative);
                    if (!File.Exists(source))
                    {
                        missing.Add(relative);
                        continue;
                    }
                    var directory = snapshotDirectory();
                    var snapshot = Path.Combine(directory, Guid.NewGuid().ToString("N"));
                    await CopyBoundedAsync(source, snapshot, ct).ConfigureAwait(false);
                    exported.Add(new(Path.GetFileName(source), snapshot, GuessMime(source)));
                }
                if (missing.Count > 0) content["missing_output_files"] = missing;
                return new(content, exported);
            }
            finally { Store.Touch(work); }
        }
        finally { _slot.Release(); }
    }

    private async Task CopyBoundedAsync(string source, string destination, CancellationToken ct, bool import = false)
    {
        await using var input = File.OpenRead(source);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[65536];
        long total = 0;
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > _config().MaxFileMib * 1024L * 1024) throw new IOException("文件超过传输限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (import) Identity.SetAccess(output.SafeFileHandle, writable: true);
        }
        catch { output.Close(); File.Delete(destination); throw; }
    }

    internal static string GuessMime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
        ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".ogg" => "audio/ogg", ".m4a" => "audio/mp4", ".flac" => "audio/flac",
        ".mp4" => "video/mp4", ".webm" => "video/webm", ".csv" => "text/csv", ".txt" or ".py" => "text/plain", ".json" => "application/json", ".pdf" => "application/pdf", _ => "application/octet-stream"
    };

    internal async Task<JsonObject> StatusAsync(CancellationToken ct)
    {
        if (!_isWorker) return await PoolStatusAsync(ct).ConfigureAwait(false);
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            await StorageAsync(ct).ConfigureAwait(false);
            return new JsonObject { ["cpu_cores"] = _config().CpuCores, ["memory_mib"] = _config().MemoryMib, ["storage_gib"] = _config().StorageGib,
                ["used_bytes"] = Store.UsedBytes(), ["available_bytes"] = Store.AvailableBytes(), ["retention_hours"] = _config().RetentionHours,
                ["temporary_tasks"] = Store.Records().Count, ["environments"] = new JsonArray(Store.Environments().Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["container_user"] = Identity.DockerUser, ["allow_everyone"] = _config().AllowEveryone, ["sandbox_image"] = _config().SandboxImage, ["image_ready"] = _imageReady,
                ["upstream_proxy_enabled"] = !string.IsNullOrWhiteSpace(_config().UpstreamProxy), ["bare_commands_enabled"] = _config().BareCommandsEnabled,
                ["container_idle_seconds"] = _config().ContainerIdleSeconds, ["container_ready"] = _worker is not null,
                ["execution"] = "bash/python", ["network"] = "public HTTP(S) proxy only; private and host destinations blocked" };
        }
        finally { _slot.Release(); }
    }

    internal async Task<int> CleanupAsync(CancellationToken ct)
    {
        if (!_isWorker) return await CleanupPoolAsync(ct).ConfigureAwait(false);
        // Maintenance must not queue behind a running command or count its runtime as idle.
        if (!await _slot.WaitAsync(0, ct).ConfigureAwait(false)) return 0;
        try
        {
            await StorageAsync(ct).ConfigureAwait(false);
            if (!_config().Enabled || _config().ContainerIdleSeconds == 0 || _time.GetUtcNow() - _lastActivity >= TimeSpan.FromSeconds(_config().ContainerIdleSeconds) ||
                _workerTask is not null && Store.Records().Any(record => record.Job == _workerTask && Store.Expired(record)))
                await CloseResidentAsync().ConfigureAwait(false);
            return Store.Cleanup(exclude: _workerTask).Count;
        }
        finally { _slot.Release(); }
    }

    internal async Task ResetAsync(string owner, string turn, CancellationToken ct)
    {
        if (!_isWorker) { await ResetManagedAsync(owner, turn, ct).ConfigureAwait(false); return; }
        var callerToken = ct;
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
        recovery.CancelAfter(TimeSpan.FromSeconds(110));
        ct = recovery.Token;
        var id = WorkspaceStore.TaskId(owner, turn);
        Task[] cancellations;
        lock (_operationsGate)
        {
            if (!_resetting.Add(id)) throw new IOException("当前任务正在重置，请稍后重试。");
            cancellations = _operations.TryGetValue(id, out var operations)
                ? operations.Select(operation => operation.CancelAsync()).ToArray() : [];
        }
        try
        {
            await Task.WhenAll(cancellations).WaitAsync(ct).ConfigureAwait(false);
            // Cancellation releases the execution slot after containers and networks have been removed.
            if (!await _slot.WaitAsync(TimeSpan.FromSeconds(75), ct).ConfigureAwait(false))
                throw new IOException("重置等待超时，临时文件尚未删除；请检查 Docker 状态后重试。其他任务和永久区未重置。");
            try
            {
                await StorageAsync(ct).ConfigureAwait(false);
                if (_workerTask == id) await CloseResidentAsync().ConfigureAwait(false);
                var filters = new[] { "--filter", "label=uk.greepar.playground.owner=" + _owner,
                    "--filter", "label=uk.greepar.playground.task=" + id };
                var containers = await DockerAsync(["ps", "-aq", .. filters], 10, ct).ConfigureAwait(false);
                foreach (var container in containers.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (Regex.IsMatch(container, "^[a-f0-9]{12,64}$")) await DockerAsync(["rm", "-f", container], 10, ct).ConfigureAwait(false);
                var networks = await DockerAsync(["network", "ls", "-q", .. filters], 10, ct).ConfigureAwait(false);
                foreach (var network in networks.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (Regex.IsMatch(network, "^[a-f0-9]{12,64}$")) await DockerAsync(["network", "rm", network], 10, ct).ConfigureAwait(false);
                Store.Remove(id);
            }
            finally { _slot.Release(); }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        { throw new IOException("重置超时，请检查 Docker 状态后重试；其他任务和永久区未重置。"); }
        finally { lock (_operationsGate) _resetting.Remove(id); }
    }

    internal async Task<string> MaintainEnvironmentAsync(string environment, IReadOnlyList<string> packages, bool create, CancellationToken ct)
    {
        if (!_isWorker) return await MaintainPoolEnvironmentAsync(environment, packages, create, ct).ConfigureAwait(false);
        EnvironmentName(environment);
        if (packages.Count > 0) Packages(packages);
        if (!create && packages.Count == 0) throw new ArgumentException("请至少填写一个包名。");
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            await PrepareAsync(ct).ConfigureAwait(false);
            await CloseResidentAsync().ConfigureAwait(false);
            Store.Cleanup(64 * 1024 * 1024);
            var path = Path.Combine(Store.Permanent, "envs", environment);
            WorkspaceStore.RejectLinks(path);
            if (create && Directory.Exists(path)) throw new ArgumentException("环境已存在，创建不会覆盖现有环境。");
            if (!create && !Directory.Exists(path)) throw new ArgumentException("环境不存在，请先创建。");
            var remote = "/permanent/envs/" + environment;
            await using var network = await OpenEgressAsync("shirobot-playground-admin-" + Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
            async Task<string> Run(string python, IReadOnlyList<string> command)
            {
                var name = "shirobot-playground-admin-" + Guid.NewGuid().ToString("N");
                var args = BaseContainerArguments(name, "admin", tempMib: 512);
                args.AddRange([.. EgressArguments(network.Network),
                    "--tmpfs", $"/workspace:rw,nosuid,nodev,size=64m,uid={Identity.Uid},gid={Identity.Gid},mode=0700",
                    "--mount", DockerHost.BindMount(path, remote),
                    "--entrypoint", python, "--env", "HOME=/workspace", "--env", "TMPDIR=/tmp", RuntimeImage]);
                args.AddRange(command);
                try { var result = await DockerAsync(args, 300, ct).ConfigureAwait(false); return result.Output + result.Error; }
                finally { await DockerAsync(["rm", "-f", name], 20, CancellationToken.None, check: false).ConfigureAwait(false); }
            }
            var output = "";
            if (create) Directory.CreateDirectory(path);
            try
            {
                Identity.PrepareWritableTree(path);
                if (create) output = await Run("python", ["-m", "venv", remote]).ConfigureAwait(false);
            }
            catch
            {
                if (create && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
                throw;
            }
            if (packages.Count > 0) output += await Run(remote + "/bin/python", ["-m", "pip", "install", "--no-cache-dir", "--no-input", "--", .. packages]).ConfigureAwait(false);
            return output.Length == 0 ? "永久环境已创建；自动清理不会删除此环境。" : output;
        }
        finally { _slot.Release(); }
    }

    internal async Task UploadPermanentAsync(string filename, byte[] content, CancellationToken ct)
    {
        using var storageUse = !_isWorker ? await UseStorageAsync(ct).ConfigureAwait(false) : null;
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            await StorageAsync(ct).ConfigureAwait(false);
            if (filename != Path.GetFileName(filename) || content.LongLength > _config().MaxFileMib * 1024L * 1024) throw new ArgumentException("文件名或大小无效。");
            Store.Cleanup(content.LongLength);
            var target = WorkspaceStore.SafePath(Path.Combine(Store.Permanent, "files"), filename);
            await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            Identity.SetAccess(stream.SafeFileHandle, writable: false);
        }
        finally { _slot.Release(); }
    }
}
