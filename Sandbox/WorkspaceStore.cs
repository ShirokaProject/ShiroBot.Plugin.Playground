using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record Workspace(string Id, string Directory, bool Replaced = false);
internal sealed record WorkspaceFile(string Path, long Bytes);
internal sealed class JobRecord
{
    [JsonPropertyName("job")] public string Job { get; set; } = "";
    [JsonPropertyName("created")] public double Created { get; set; }
    [JsonPropertyName("last_used")] public double LastUsed { get; set; }
}

/// <summary>Only temporary/ and matching task metadata are deletion targets. Engine serializes all access.</summary>
internal sealed class WorkspaceStore(string storage, string state, Func<PlaygroundConfig> config,
    Func<double>? clock = null, Func<long>? freeSpace = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _active = [];
    internal void Pin(string id) { lock (_gate) _active[id] = _active.GetValueOrDefault(id) + 1; }
    internal void Unpin(string id) { lock (_gate) { if (--_active[id] == 0) _active.Remove(id); } }
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string Root { get; } = Path.GetFullPath(storage);
    public string State { get; } = Path.GetFullPath(state);
    public string Temporary => Path.Combine(Root, "temporary");
    public string Permanent => Path.Combine(Root, "permanent");
    private double Now => clock?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;

    internal void Initialize()
    {
        foreach (var directory in new[] { Root, Temporary, State, Path.Combine(Permanent, "envs"), Path.Combine(Permanent, "files"), Path.Combine(Permanent, "packages") })
        {
            RejectLinks(directory);
            Directory.CreateDirectory(directory);
        }
    }

    internal static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(current).LinkTarget is not null) throw new ArgumentException("符号链接不能用于工作区或文件传递。");
    }

    internal static string SafePath(string root, string relative, bool existing = false)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 512 || Path.IsPathRooted(relative) || relative.Any(char.IsControl) || relative.Contains('\\') ||
            relative.Split('/').Any(part => part is "" or "." or ".." || part.StartsWith('.'))) throw new ArgumentException("必须使用任务中的非隐藏相对路径。");
        if (OperatingSystem.IsWindows() && relative.Split('/').Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            part.EndsWith(' ') || part.EndsWith('.') || Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new ArgumentException("文件路径包含宿主不支持的名称。");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new ArgumentException("文件路径超出任务目录。");
        RejectLinks(full);
        if (existing && (!File.Exists(full) || Directory.Exists(full))) throw new ArgumentException("当前任务中没有这个文件。");
        return full;
    }

    internal Workspace Open(string owner, string turn, long required = 0, bool inUse = false)
    {
        lock (_gate)
        {
        var id = TaskId(owner, turn);
        Cleanup(required, exclude: id);
        var old = Read(id);
        var replaced = !inUse && old is not null && Expired(old);
        if (replaced) Remove(id);
        var directory = Path.Combine(Temporary, id);
        RejectLinks(directory);
        Directory.CreateDirectory(directory);
        var record = Read(id) ?? new JobRecord { Job = id, Created = Now };
        record.LastUsed = Now;
        Save(record);
        return new(id, directory, replaced);
        }
    }

    internal bool Expired(JobRecord record) => Now - Math.Max(record.Created, record.LastUsed) >= config().RetentionHours * 3600;

    internal static string TaskId(string owner, string turn)
    {
        if (!Regex.IsMatch(turn, "^[a-f0-9]{32}$") || string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("调用方未提供有效的任务标识。");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + ":" + turn)))[..32].ToLowerInvariant();
    }

    internal void Touch(Workspace workspace)
    {
        lock (_gate)
        {
        var record = Read(workspace.Id);
        if (record is null) return;
        record.LastUsed = Now;
        Save(record);
        }
    }

    private JobRecord? Read(string id)
    {
        var path = Path.Combine(State, id + ".json");
        RejectLinks(path);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<JobRecord>(File.ReadAllText(path), Json); }
        catch (JsonException) { return null; }
    }

    private void Save(JobRecord record)
    {
        var path = Path.Combine(State, record.Job + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(record, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }

    internal IReadOnlyList<JobRecord> Records() { lock (_gate) return Directory.EnumerateFiles(State, "*.json")
        .Select(Path.GetFileNameWithoutExtension).Where(id => id is not null && Regex.IsMatch(id, "^[a-f0-9]{32}$"))
        .Select(id => Read(id!)).OfType<JobRecord>().Where(record => Regex.IsMatch(record.Job, "^[a-f0-9]{32}$")).ToArray(); }

    internal long UsedBytes() => TreeBytes(Root);
    internal long AvailableBytes()
    {
        var physical = freeSpace?.Invoke() ?? new DriveInfo(Root).AvailableFreeSpace;
        return Math.Min(physical, Math.Max(0, config().StorageGib * 1024L * 1024 * 1024 - UsedBytes()));
    }

    private long TreeBytes(string root, bool retryAccess = true)
    {
        long total = 0;
        try
        {
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            try
            {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo directory) total += TreeBytes(directory.FullName);
            else if (entry is FileInfo file) total += file.Length;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException) when (retryAccess && !OperatingSystem.IsWindows() &&
            root.StartsWith(Temporary + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            // A task may chmod its own directories. Restore traversal for accounting
            // so it cannot break other users' commands or hide bytes from the quota.
            File.SetUnixFileMode(root, File.GetUnixFileMode(root) | UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return TreeBytes(root, retryAccess: false);
        }
        return total;
    }

    internal IReadOnlyList<string> Cleanup(long required = 0, string? exclude = null)
    {
        lock (_gate)
        {
        var removed = new List<string>();
        var records = Records().Where(record => record.Job != exclude && !_active.ContainsKey(record.Job)).OrderBy(record => record.LastUsed).ToArray();
        // Expiry does not require a capacity scan per task. Reclaim expired jobs
        // first, then measure the complete filesystem once before LRU eviction.
        foreach (var record in records)
        {
            if (Expired(record))
            {
                Remove(record.Job);
                removed.Add(record.Job);
            }
        }
        var threshold = required + config().ReserveMib * 1024L * 1024;
        var available = AvailableBytes();
        foreach (var record in records)
        {
            if (available >= threshold) break;
            if (Expired(record)) continue;
            Remove(record.Job);
            removed.Add(record.Job);
            available = AvailableBytes();
        }
        if (available < threshold) throw new IOException("沙盒空间不足；旧临时任务已清理，永久环境和文件已保留。请清理永久文件或增大容量。");
        return removed;
        }
    }

    internal void Remove(string id)
    {
        lock (_gate)
        {
        if (!Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new ArgumentException("无效的任务编号。");
        var path = Path.Combine(Temporary, id);
        RejectLinks(Temporary);
        if (new DirectoryInfo(path).LinkTarget is not null) Directory.Delete(path);
        else if (Directory.Exists(path)) DeleteTree(path);
        File.Delete(Path.Combine(State, id + ".json"));
        }
    }

    private static void DeleteTree(string root)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else File.SetAttributes(root, File.GetAttributes(root) & ~FileAttributes.ReadOnly);
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo directory && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) DeleteTree(directory.FullName);
            else if (entry is DirectoryInfo) Directory.Delete(entry.FullName);
            else
            {
                if (OperatingSystem.IsWindows() && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    File.SetAttributes(entry.FullName, entry.Attributes & ~FileAttributes.ReadOnly);
                File.Delete(entry.FullName);
            }
        }
        Directory.Delete(root);
    }

    internal IReadOnlyList<WorkspaceFile> Files(Workspace workspace)
    {
        var files = new List<WorkspaceFile>();
        void Walk(string directory)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || files.Count >= 100) continue;
                if (entry is DirectoryInfo child) Walk(child.FullName);
                else if (entry is FileInfo file) files.Add(new(Path.GetRelativePath(workspace.Directory, file.FullName).Replace(Path.DirectorySeparatorChar, '/'), file.Length));
            }
        }
        Walk(workspace.Directory);
        return files;
    }

    internal IReadOnlyList<string> Environments() => new[] { "default" }.Concat(Directory.EnumerateDirectories(Path.Combine(Permanent, "envs"))
        .Where(path => new DirectoryInfo(path).LinkTarget is null).Select(Path.GetFileName).OfType<string>()).Order(StringComparer.Ordinal).ToArray();
}
