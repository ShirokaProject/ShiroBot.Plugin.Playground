using ShiroBot.SDK.Config;
using System.Text.Json.Serialization;

namespace ShiroBot.Plugin.Playground;

[ConfigModel]
public sealed class PlaygroundConfig
{
    [ConfigField("启用 Shell 和 Python 沙盒工具。", Label = "启用", Group = "access", GroupLabel = "使用权限")]
    public bool Enabled { get; set; } = true;
    [ConfigField("允许普通用户通过插件服务调用沙盒；永久环境维护仅在管理员 Dashboard 提供。", Label = "所有人可用", Group = "access", GroupLabel = "使用权限")]
    public bool AllowEveryone { get; set; }
    [ConfigField("Docker 命令位置。macOS 默认使用 OrbStack 的 /usr/local/bin/docker。", Label = "Docker 路径", Group = "runtime", GroupLabel = "运行环境")]
    public string DockerPath { get; set; } = OperatingSystem.IsMacOS() ? "/usr/local/bin/docker" : "docker";
    [ConfigField("Playground 的专用 GHCR 镜像；支持版本标签或 @sha256 摘要。首次使用缺少镜像时自动拉取，修改后需重载。", Label = "沙盒镜像", Group = "runtime", GroupLabel = "运行环境")]
    public string SandboxImage { get; set; } = "ghcr.io/shirokaproject/playground-python:0.2.1";
    [ConfigField("pip 下载源；默认使用清华大学镜像，留空使用 PyPI 官方源。", Label = "pip 源", Group = "runtime", GroupLabel = "运行环境")]
    public string PipIndexUrl { get; set; } = "https://pypi.tuna.tsinghua.edu.cn/simple";
    [ConfigField("所有任务共用此计算预算，每次只运行一个任务容器。执行期间另有上限 0.1 核 / 64 MiB 的联网代理。", Label = "CPU 核数", Min = 0.25, Max = 32, Group = "resources", GroupLabel = "资源限制")]
    public double CpuCores { get; set; } = 2;
    [ConfigField("容器内存上限，禁用额外交换空间。", Label = "内存 MiB", Min = 128, Max = 65536, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("memory_mib")] public int MemoryMiB { get; set; } = 1536;
    [ConfigField("永久区和临时任务共享的存储预算。macOS 自动创建此容量的独立磁盘映像。", Label = "存储 GiB", Min = 1, Max = 1024, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("storage_gib")] public int StorageGiB { get; set; } = 20;
    [ConfigField("留空使用插件 data/storage；迁移时可指向已有存储挂载点。", Label = "存储目录", Group = "storage", GroupLabel = "存储与清理")]
    public string StoragePath { get; set; } = "";
    [ConfigField("留空使用存储目录旁的 storage.sparsebundle。已有磁盘会保留容量和永久文件。", Label = "macOS 磁盘映像", Group = "storage", GroupLabel = "存储与清理")]
    public string DiskImagePath { get; set; } = "";
    [ConfigField("留空使用插件 data/state；迁移时可指向已有任务状态目录。", Label = "任务状态目录", Group = "storage", GroupLabel = "存储与清理")]
    public string StatePath { get; set; } = "";
    [ConfigField("临时任务从创建开始计算保留时间。永久环境和永久文件不参与清理。", Label = "临时保留小时", Min = 1, Max = 720, Group = "storage", GroupLabel = "存储与清理")]
    public int RetentionHours { get; set; } = 24;
    [ConfigField("空间低于此值时清理最久未用的已结束任务。", Label = "预留空间 MiB", Min = 16, Max = 4096, Group = "storage", GroupLabel = "存储与清理")]
    [JsonPropertyName("reserve_mib")] public int ReserveMiB { get; set; } = 256;
    [ConfigField("单个输入或输出文件的大小上限。AIChat 自身还有每轮总量限制。", Label = "单文件 MiB", Min = 1, Max = 80, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("max_file_mib")] public int MaxFileMiB { get; set; } = 80;
    [ConfigField("单次脚本或 pip 的最长运行时间。", Label = "执行超时秒", Min = 1, Max = 300, Group = "resources", GroupLabel = "资源限制")]
    public int TimeoutSeconds { get; set; } = 240;

    internal void Validate()
    {
        if (CpuCores is < 0.25 or > 32 || !double.IsFinite(CpuCores) || MemoryMiB is < 128 or > 65536 || StorageGiB is < 1 or > 1024 ||
            RetentionHours is < 1 or > 720 || ReserveMiB is < 16 or > 4096 || MaxFileMiB is < 1 or > 80 || TimeoutSeconds is < 1 or > 300)
            throw new ArgumentException("沙盒资源限制超出有效范围。");
        if (string.IsNullOrWhiteSpace(DockerPath) ||
            string.IsNullOrWhiteSpace(SandboxImage) || SandboxImage.StartsWith('-')) throw new ArgumentException("Docker 和镜像名称不能为空或以 - 开头。");
        if (!string.IsNullOrWhiteSpace(PipIndexUrl) &&
            (!Uri.TryCreate(PipIndexUrl.Trim(), UriKind.Absolute, out var index) || index.Scheme is not ("http" or "https")))
            throw new ArgumentException("pip 源必须是 http 或 https URL，或留空使用官方源。");
    }
}
