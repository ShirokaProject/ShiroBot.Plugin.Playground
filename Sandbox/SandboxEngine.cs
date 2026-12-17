using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record InputFile(string Name, string Path, long Bytes);
internal sealed record OutputFile(string Name, string Path, string Mime);
internal sealed record RunResult(JsonObject Result, IReadOnlyList<OutputFile> Files);

/// <summary>Runs one short-lived bounded container at a time; only its own task is mounted writable.</summary>
internal sealed partial class SandboxEngine
{
    private readonly Func<PlaygroundConfig> _config;
    private readonly IProcessRunner _process;
    private readonly SemaphoreSlim _slot = new(1);
    private readonly string _data;
    private readonly string _owner;
    private SandboxIdentity _identity = null!;
    private bool _storageReady;
    private bool _imageReady;
    public WorkspaceStore Store { get; }

    internal SandboxEngine(string data, Func<PlaygroundConfig> config, IProcessRunner? process = null)
    {
        _config = config;
        _process = process ?? new ProcessRunner();
        _data = Path.GetFullPath(data);
        var settings = config();
        settings.Validate();
        Store = new(string.IsNullOrWhiteSpace(settings.StoragePath) ? Path.Combine(_data, "storage") : settings.StoragePath,
            string.IsNullOrWhiteSpace(settings.StatePath) ? Path.Combine(_data, "state") : settings.StatePath, config);
        _owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_data)))[..16].ToLowerInvariant();
    }

    private async Task<ProcessResult> DockerAsync(IReadOnlyList<string> arguments, int timeout, CancellationToken ct, string? input = null, bool check = true)
    {
        var result = await _process.RunAsync(_config().DockerPath, arguments, input, timeout, ct).ConfigureAwait(false);
        if (check && result.ExitCode != 0) throw new IOException("Docker 执行失败：" + result.Error[^Math.Min(result.Error.Length, 1500)..]);
        return result;
    }

    private async Task StorageAsync(CancellationToken ct)
    {
        if (_storageReady) return;
        Directory.CreateDirectory(_data);
        if (OperatingSystem.IsMacOS())
        {
            var image = string.IsNullOrWhiteSpace(_config().DiskImagePath) ? Path.Combine(_data, "storage.sparsebundle") : Path.GetFullPath(_config().DiskImagePath);
            if (!Directory.Exists(image) && !File.Exists(image))
            {
                if (Directory.Exists(Store.Root) && Directory.EnumerateFileSystemEntries(Store.Root).Any()) throw new IOException("存储目录已有数据但磁盘映像不存在，不能覆盖。请配置现有磁盘映像路径。");
                var created = await _process.RunAsync("/usr/bin/hdiutil", ["create", "-size", _config().StorageGiB + "g", "-type", "SPARSEBUNDLE", "-fs", "APFS", "-volname", "ShiroBotPlayground", image], null, 60, ct).ConfigureAwait(false);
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
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        await StorageAsync(ct).ConfigureAwait(false);
        if (_imageReady) return;
        var image = _config().SandboxImage;
        string[] inspect = ["image", "inspect", "--format", "{{ index .Config.Labels \"io.shiroka.playground.protocol\" }}", image];
        var inspected = await DockerAsync(inspect, 15, ct, check: false).ConfigureAwait(false);
        if (inspected.ExitCode != 0)
        {
            await DockerAsync(["pull", image], 300, ct).ConfigureAwait(false);
            inspected = await DockerAsync(inspect, 15, ct).ConfigureAwait(false);
        }
        if (inspected.Output.Trim() != "2") throw new IOException("镜像不支持 Playground 运行协议 2，请使用 Playground 0.2.0 或更新的专用镜像。");
        var stale = await DockerAsync(["ps", "-aq", "--filter", "label=uk.greepar.playground.owner=" + _owner], 15, ct).ConfigureAwait(false);
        foreach (var id in stale.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (Regex.IsMatch(id, "^[a-f0-9]{12,64}$")) await DockerAsync(["rm", "-f", id], 20, ct).ConfigureAwait(false);
        var networks = await DockerAsync(["network", "ls", "-q", "--filter", "label=uk.greepar.playground.owner=" + _owner], 15, ct).ConfigureAwait(false);
        foreach (var id in networks.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (Regex.IsMatch(id, "^[a-f0-9]{12,64}$")) await DockerAsync(["network", "rm", id], 20, ct).ConfigureAwait(false);
        _imageReady = true;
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

    private List<string> ContainerArguments(string name, string network, int tempMiB = 64)
    {
        var config = _config();
        var arguments = new List<string> {
            "run", "--rm", "--name", name, "--label", "uk.greepar.playground.owner=" + _owner,
            "--cpus", config.CpuCores.ToString(CultureInfo.InvariantCulture), "--memory", config.MemoryMiB + "m", "--memory-swap", config.MemoryMiB + "m",
            "--pids-limit", "128", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--init", "--user", _identity.DockerUser,
            "--tmpfs", $"/tmp:rw,nosuid,nodev,size={tempMiB}m", "--log-driver", "none" };
        arguments.AddRange(EgressArguments(network));
        if (!string.IsNullOrWhiteSpace(config.PipIndexUrl))
            arguments.AddRange(["--env", "PIP_INDEX_URL=" + config.PipIndexUrl.Trim()]);
        return arguments;
    }

    internal async Task<RunResult> ExecuteAsync(string owner, string turn, string action, string? code, IReadOnlyList<string> packages,
        string? environment, int timeoutSeconds, IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshotDirectory, CancellationToken ct,
        string? workingDirectory = null)
    {
        if (action is not ("run" or "exec" or "install")) throw new ArgumentException("未知的执行类型。");
        if (action is "run" or "exec" && (string.IsNullOrWhiteSpace(code) || code.Length > 200000)) throw new ArgumentException("脚本应包含 1–200000 个字符。");
        if (action == "install") Packages(packages);
        if (inputs.Count > 16 || outputs.Count > 16) throw new ArgumentException("一次最多传递 16 个文件。");
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PrepareAsync(ct).ConfigureAwait(false);
            var work = Store.Open(owner, turn);
            try
            {
                _identity.PrepareDirectory(work.Directory, writable: true);
                long required = action == "install" ? 64L * 1024 * 1024 : 0;
                var imported = new JsonArray();
                foreach (var input in inputs)
                {
                    var source = new FileInfo(input.Path);
                    if (!Path.IsPathFullyQualified(input.Path) || !source.Exists || source.Length > _config().MaxFileMiB * 1024L * 1024) throw new ArgumentException("输入文件不存在或超过传输限制。");
                    required += source.Length;
                }
                Store.Cleanup(required, work.Id);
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
                var request = new JsonObject { ["action"] = action, ["python"] = Python(environment), ["timeout"] = Math.Clamp(timeoutSeconds, 1, _config().TimeoutSeconds) };
                if (action is "run" or "exec") request["code"] = code;
                else request["packages"] = new JsonArray(packages.Select(package => (JsonNode?)JsonValue.Create(package)).ToArray());
                if (action == "exec")
                {
                    var relative = string.IsNullOrWhiteSpace(workingDirectory) ? "." : workingDirectory;
                    var directory = relative == "." ? work.Directory : WorkspaceStore.SafePath(work.Directory, relative);
                    if (!Directory.Exists(directory)) throw new ArgumentException("工作目录不存在，请先在任务中创建。");
                    request["working_directory"] = relative;
                }
                var name = "shirobot-playground-" + Guid.NewGuid().ToString("N");
                ProcessResult result;
                await using var network = await OpenEgressAsync(name, ct).ConfigureAwait(false);
                try
                {
                    var arguments = ContainerArguments(name, network.Network);
                    arguments.AddRange(["-i", "--mount", "type=bind,source=" + work.Directory + ",target=/workspace",
                        "--mount", "type=bind,source=" + Store.Permanent + ",target=/permanent,readonly", _config().SandboxImage]);
                    result = await DockerAsync(arguments, request["timeout"]!.GetValue<int>() + 30, ct, request.ToJsonString()).ConfigureAwait(false);
                }
                finally { await DockerAsync(["rm", "-f", name], 20, CancellationToken.None, check: false).ConfigureAwait(false); }
                var content = JsonNode.Parse(result.Output) as JsonObject ?? throw new IOException("沙盒返回了无效的执行结果。");
                content["files"] = JsonSerializer.SerializeToNode(Store.Files(work), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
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
                if (total > _config().MaxFileMiB * 1024L * 1024) throw new IOException("文件超过传输限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (import) _identity.SetAccess(output.SafeFileHandle, writable: true);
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
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StorageAsync(ct).ConfigureAwait(false);
            return new JsonObject { ["cpu_cores"] = _config().CpuCores, ["memory_mib"] = _config().MemoryMiB, ["storage_gib"] = _config().StorageGiB,
                ["used_bytes"] = Store.UsedBytes(), ["available_bytes"] = Store.AvailableBytes(), ["retention_hours"] = _config().RetentionHours,
                ["temporary_tasks"] = Store.Records().Count, ["environments"] = new JsonArray(Store.Environments().Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["container_user"] = _identity.DockerUser, ["allow_everyone"] = _config().AllowEveryone, ["sandbox_image"] = _config().SandboxImage, ["image_ready"] = _imageReady,
                ["execution"] = "bash/python", ["network"] = "public HTTP(S) proxy only; private and host destinations blocked" };
        }
        finally { _slot.Release(); }
    }

    internal async Task<int> CleanupAsync(CancellationToken ct)
    {
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try { await StorageAsync(ct).ConfigureAwait(false); return Store.Cleanup().Count; }
        finally { _slot.Release(); }
    }

    internal async Task ResetAsync(string owner, string turn, CancellationToken ct)
    {
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try { await StorageAsync(ct).ConfigureAwait(false); var work = Store.Open(owner, turn); Store.Remove(work.Id); }
        finally { _slot.Release(); }
    }

    internal async Task<string> MaintainEnvironmentAsync(string environment, IReadOnlyList<string> packages, bool create, CancellationToken ct)
    {
        EnvironmentName(environment);
        if (packages.Count > 0) Packages(packages);
        if (!create && packages.Count == 0) throw new ArgumentException("请至少填写一个包名。");
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PrepareAsync(ct).ConfigureAwait(false);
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
                var args = ContainerArguments(name, network.Network, tempMiB: 512);
                args.AddRange(["--tmpfs", $"/workspace:rw,nosuid,nodev,size=64m,uid={_identity.Uid},gid={_identity.Gid},mode=0700",
                    "--mount", $"type=bind,source={path},target={remote}", "--entrypoint", python,
                    "--env", "HOME=/workspace", "--env", "TMPDIR=/tmp", _config().SandboxImage]);
                args.AddRange(command);
                try { var result = await DockerAsync(args, 300, ct).ConfigureAwait(false); return result.Output + result.Error; }
                finally { await DockerAsync(["rm", "-f", name], 20, CancellationToken.None, check: false).ConfigureAwait(false); }
            }
            var output = "";
            if (create) Directory.CreateDirectory(path);
            try
            {
                _identity.PrepareWritableTree(path);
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
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StorageAsync(ct).ConfigureAwait(false);
            if (filename != Path.GetFileName(filename) || content.LongLength > _config().MaxFileMiB * 1024L * 1024) throw new ArgumentException("文件名或大小无效。");
            Store.Cleanup(content.LongLength);
            var target = WorkspaceStore.SafePath(Path.Combine(Store.Permanent, "files"), filename);
            await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            _identity.SetAccess(stream.SafeFileHandle, writable: false);
        }
        finally { _slot.Release(); }
    }
}
