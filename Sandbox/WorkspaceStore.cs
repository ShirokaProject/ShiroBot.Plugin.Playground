using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record Workspace(string Id, string Directory);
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
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new ArgumentException("文件路径超出任务目录。");
        RejectLinks(full);
        if (existing && (!File.Exists(full) || Directory.Exists(full))) throw new ArgumentException("当前任务中没有这个文件。");
        return full;
    }

    internal Workspace Open(string owner, string turn)
    {
        if (!Regex.IsMatch(turn, "^[a-f0-9]{32}$") || string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("AIChat 未提供有效的本轮任务标识，请更新 AIChat。");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + ":" + turn)))[..32].ToLowerInvariant();
        Cleanup(exclude: id);
        var old = Read(id);
        if (old is not null && Now - old.Created >= config().RetentionHours * 3600) Remove(id);
        var directory = Path.Combine(Temporary, id);
        RejectLinks(directory);
        Directory.CreateDirectory(directory);
        var record = Read(id) ?? new JobRecord { Job = id, Created = Now };
        record.LastUsed = Now;
        Save(record);
        return new(id, directory);
    }

    internal void Touch(Workspace workspace)
    {
        var record = Read(workspace.Id);
        if (record is null) return;
        record.LastUsed = Now;
        Save(record);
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

    internal IReadOnlyList<JobRecord> Records() => Directory.EnumerateFiles(State, "*.json")
        .Select(Path.GetFileNameWithoutExtension).Where(id => id is not null && Regex.IsMatch(id, "^[a-f0-9]{32}$"))
        .Select(id => Read(id!)).OfType<JobRecord>().Where(record => Regex.IsMatch(record.Job, "^[a-f0-9]{32}$")).ToArray();

    internal long UsedBytes() => TreeBytes(Root);
    internal long AvailableBytes()
    {
        var physical = freeSpace?.Invoke() ?? new DriveInfo(Root).AvailableFreeSpace;
        return Math.Min(physical, Math.Max(0, config().StorageGiB * 1024L * 1024 * 1024 - UsedBytes()));
    }

    private static long TreeBytes(string root)
    {
        long total = 0;
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (entry is DirectoryInfo directory) total += TreeBytes(directory.FullName);
            else if (entry is FileInfo file) total += file.Length;
        }
        return total;
    }

    internal IReadOnlyList<string> Cleanup(long required = 0, string? exclude = null)
    {
        var removed = new List<string>();
        foreach (var record in Records().OrderBy(record => record.LastUsed))
        {
            if (record.Job == exclude) continue;
            if (Now - record.Created >= config().RetentionHours * 3600 || AvailableBytes() < required + config().ReserveMiB * 1024L * 1024)
            {
                Remove(record.Job);
                removed.Add(record.Job);
            }
        }
        if (AvailableBytes() < required + config().ReserveMiB * 1024L * 1024) throw new IOException("沙盒空间不足；旧临时任务已清理，永久环境和文件已保留。请清理永久文件或增大容量。");
        return removed;
    }

    internal void Remove(string id)
    {
        if (!Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new ArgumentException("无效的任务编号。");
        var path = Path.Combine(Temporary, id);
        RejectLinks(Temporary);
        if (new DirectoryInfo(path).LinkTarget is not null) Directory.Delete(path);
        else if (Directory.Exists(path)) DeleteTree(path);
        File.Delete(Path.Combine(State, id + ".json"));
    }

    private static void DeleteTree(string root)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo directory && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) DeleteTree(directory.FullName);
            else if (entry is DirectoryInfo) Directory.Delete(entry.FullName);
            else File.Delete(entry.FullName);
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
                else if (entry is FileInfo file) files.Add(new(Path.GetRelativePath(workspace.Directory, file.FullName), file.Length));
            }
        }
        Walk(workspace.Directory);
        return files;
    }

    internal IReadOnlyList<string> Environments() => new[] { "default" }.Concat(Directory.EnumerateDirectories(Path.Combine(Permanent, "envs"))
        .Where(path => new DirectoryInfo(path).LinkTarget is null).Select(Path.GetFileName).OfType<string>()).Order(StringComparer.Ordinal).ToArray();
}
