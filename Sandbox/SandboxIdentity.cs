using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record SandboxIdentity(int Uid, int Gid, bool ManageOwnership)
{
    private const int SandboxId = 65532;
    internal string DockerUser => $"{Uid}:{Gid}";

    internal static SandboxIdentity FromHost(int uid, int gid)
    {
        if (uid == 0 && gid >= 0 && OperatingSystem.IsLinux()) return new(SandboxId, SandboxId, true);
        if (uid <= 0 || gid <= 0) throw new IOException("无法安全映射沙盒身份，请使用非 root 用户和组运行宿主。");
        return new(uid, gid, false);
    }

    internal static async Task<SandboxIdentity> ResolveAsync(IProcessRunner process, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return new(1000, 1000, false);
        var uid = await process.RunAsync("/usr/bin/id", ["-u"], null, 5, ct).ConfigureAwait(false);
        var gid = await process.RunAsync("/usr/bin/id", ["-g"], null, 5, ct).ConfigureAwait(false);
        if (uid.ExitCode != 0 || gid.ExitCode != 0 || !int.TryParse(uid.Output.Trim(), out var user) || !int.TryParse(gid.Output.Trim(), out var group))
            throw new IOException("无法获取执行用户身份。");
        return FromHost(user, group);
    }

    // Only touch the mount points and newly created files. Never recurse into task-controlled trees.
    internal void PrepareDirectory(string path, bool writable)
    {
        if (!ManageOwnership || !OperatingSystem.IsLinux()) return;
        WorkspaceStore.RejectLinks(path);
        var (directory, noFollow) = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
            ? (0x4000, 0x8000) : (0x10000, 0x20000);
        const int closeOnExec = 0x80000;
        using var handle = new SafeFileHandle(Open(path, directory | noFollow | closeOnExec), ownsHandle: true);
        if (handle.IsInvalid) throw new IOException("无法打开沙盒目录。", new Win32Exception(Marshal.GetLastPInvokeError()));
        SetAccess(handle, writable, isDirectory: true);
    }

    // Administrator-maintained environments may predate the dedicated sandbox identity.
    // lchown changes symlink ownership itself and never follows a link outside the environment.
    internal void PrepareWritableTree(string path)
    {
        if (!ManageOwnership || !OperatingSystem.IsLinux()) return;
        WorkspaceStore.RejectLinks(path);
        if (!Directory.Exists(path)) throw new IOException("沙盒目录不存在。");
        ChownTree(path);
        PrepareDirectory(path, writable: true);
    }

    private void ChownTree(string directory)
    {
        LchownChecked(directory);
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            LchownChecked(entry.FullName);
            if (entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) ChownTree(entry.FullName);
        }
    }

    private void LchownChecked(string path)
    {
        if (Lchown(path, Uid, Gid) != 0)
            throw new IOException("无法设置沙盒目录所有权，已停止操作。", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal void SetAccess(SafeFileHandle handle, bool writable, bool isDirectory = false)
    {
        if (!ManageOwnership || !OperatingSystem.IsLinux()) return;
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (isDirectory) mode |= UnixFileMode.UserExecute;
        if (!writable) mode |= UnixFileMode.GroupRead | (isDirectory ? UnixFileMode.GroupExecute : 0);
        if (Chown(handle, writable ? Uid : 0, Gid) != 0)
            throw new IOException("无法设置沙盒文件所有者，已停止操作。", new Win32Exception(Marshal.GetLastPInvokeError()));
        try { File.SetUnixFileMode(handle, mode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("无法设置沙盒文件权限，已停止操作。", ex);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fchown", SetLastError = true)]
    private static extern int Chown(SafeFileHandle handle, int uid, int gid);

    [DllImport("libc", EntryPoint = "lchown", SetLastError = true)]
    private static extern int Lchown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int uid, int gid);
}
