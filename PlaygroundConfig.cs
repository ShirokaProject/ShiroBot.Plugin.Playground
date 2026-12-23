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
    [ConfigField("开启后可用 #pl <Bash 命令> 直接执行沙盒命令；遵循所有人可用设置。管理员可用 #pl on/off 切换，status/reset 不受此开关影响。", Label = "允许 #pl 裸命令", Group = "access", GroupLabel = "使用权限")]
    public bool BareCommandsEnabled { get; set; }
    [ConfigField("留空自动定位，优先使用 OrbStack，其次使用 Docker；也可填写 Docker 可执行文件完整路径以手动指定。", Label = "Docker / OrbStack 路径", Group = "runtime", GroupLabel = "运行环境")]
    public string DockerPath { get; set; } = "";
    [ConfigField("默认使用 latest，插件加载或重载时后台拉取一次，之后每 24 小时检查更新。拉取失败时继续使用兼容的本地镜像；更新后下次执行重建容器。其他版本标签或 @sha256 摘要可固定镜像。修改后需重载。", Label = "沙盒镜像", Group = "runtime", GroupLabel = "运行环境")]
    public string SandboxImage { get; set; } = "ghcr.io/shirokaproject/playground-python:latest";
    [ConfigField("pip 下载源；默认使用清华大学镜像，留空使用 PyPI 官方源。", Label = "pip 源", Group = "runtime", GroupLabel = "运行环境")]
    public string PipIndexUrl { get; set; } = "https://pypi.tuna.tsinghua.edu.cn/simple";
    [ConfigField("默认留空：沙盒经隔离网关直接访问公网。填写 http://、https:// 或 socks5:// 代理后：沙盒经隔离网关、上游代理访问公网。宿主代理可用 host.docker.internal，127.0.0.1 指容器自身；仅网关接收上游凭据。", Label = "容器上游代理", Group = "runtime", GroupLabel = "运行环境")]
    public string UpstreamProxy { get; set; } = "";
    [ConfigField("连续使用时复用容器和联网网关；空闲超过此秒数后回收，文件仍按临时保留规则保存。0 表示每次执行后立即回收。", Label = "容器空闲回收秒", Min = 0, Max = 3600, Group = "runtime", GroupLabel = "运行环境")]
    public int ContainerIdleSeconds { get; set; } = 300;
    [ConfigField("所有执行容器和联网网关共用此 CPU 预算。保存后直接更新正在运行的容器；每个活跃工作区预留 0.25 核给网关。", Label = "CPU 核数", Min = 0.5, Max = 32, Group = "resources", GroupLabel = "资源限制")]
    public double CpuCores { get; set; } = 2;
    [ConfigField("所有执行容器与网关的总内存上限，禁用额外交换空间。保存后直接更新运行中容器；每个网关预留 192 MiB。", Label = "内存 MiB", Min = 320, Max = 65536, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("memory_mib")] public int MemoryMib { get; set; } = 1536;
    [ConfigField("同一工作区的并发命令共享容器，请避免同时写入同一文件。CPU 和内存按活跃工作区均分。保存后在当前命令结束、执行位空闲时自动调整，无需重载。", Label = "并行执行位", Min = 1, Max = 8, Group = "resources", GroupLabel = "资源限制")]
    public int MaxConcurrentCommands { get; set; } = 2;
    [ConfigField("存储配额保存后立即生效；使用磁盘映像时，物理扩容等待命令结束后应用。缩小配额不删除永久数据。", Label = "存储 GiB", Min = 1, Max = 1024, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("storage_gib")] public int StorageGib { get; set; } = 20;
    [ConfigField("留空使用插件 data/storage；迁移时可指向已有存储挂载点。", Label = "存储目录", Group = "storage", GroupLabel = "存储与清理")]
    public string StoragePath { get; set; } = "";
    [ConfigField("可选原生磁盘映像路径。留空使用普通目录或复用已有 storage.sparsebundle；不支持磁盘映像的宿主使用普通目录。", Label = "磁盘映像", Group = "storage", GroupLabel = "存储与清理")]
    public string DiskImagePath { get; set; } = "";
    [ConfigField("留空使用插件 data/state；迁移时可指向已有任务状态目录。", Label = "任务状态目录", Group = "storage", GroupLabel = "存储与清理")]
    public string StatePath { get; set; } = "";
    [ConfigField("临时工作区和依赖从最后一次使用起保留这些小时，同一用户在同一会话中可跨消息复用。永久环境和永久文件不参与清理。", Label = "临时保留小时", Min = 1, Max = 720, Group = "storage", GroupLabel = "存储与清理")]
    public int RetentionHours { get; set; } = 24;
    [ConfigField("空间低于此值时清理最久未用的已结束任务。", Label = "预留空间 MiB", Min = 16, Max = 4096, Group = "storage", GroupLabel = "存储与清理")]
    [JsonPropertyName("reserve_mib")] public int ReserveMib { get; set; } = 256;
    [ConfigField("单个输入或输出文件的大小上限，默认 80 MiB，可继续调大。AIChat 自身还有每轮总量限制。", Label = "单文件 MiB", Min = 1, Group = "resources", GroupLabel = "资源限制")]
    [JsonPropertyName("max_file_mib")] public int MaxFileMib { get; set; } = 80;
    [ConfigField("单次脚本或 pip 的最长运行时间。", Label = "执行超时秒", Min = 1, Max = 300, Group = "resources", GroupLabel = "资源限制")]
    public int TimeoutSeconds { get; set; } = 240;

    internal void Validate(bool worker = false)
    {
        if (CpuCores is < 0.25 or > 32 || !double.IsFinite(CpuCores) || MemoryMib is < 128 or > 65536 || StorageGib is < 1 or > 1024 ||
            RetentionHours is < 1 or > 720 || ReserveMib is < 16 or > 4096 || MaxFileMib is < 1 || TimeoutSeconds is < 1 or > 300 || ContainerIdleSeconds is < 0 or > 3600 ||
            MaxConcurrentCommands is < 1 or > 8 || !worker && (MemoryMib / MaxConcurrentCommands - 192 < 128 || CpuCores / MaxConcurrentCommands - 0.25 < 0.25))
            throw new ArgumentException("沙盒资源限制超出有效范围。");
        if (DockerPath.Any(char.IsControl) || DockerPath.StartsWith('-') ||
            string.IsNullOrWhiteSpace(SandboxImage) || SandboxImage.Any(char.IsWhiteSpace) || SandboxImage.StartsWith('-'))
            throw new ArgumentException("Docker 路径不能包含控制字符或以 - 开头；镜像名称不能为空、包含空白或以 - 开头。");
        if (UpstreamProxy.Length > 4096 || UpstreamProxy.Any(char.IsControl) || !string.IsNullOrWhiteSpace(UpstreamProxy) &&
            (!Uri.TryCreate(UpstreamProxy, UriKind.Absolute, out var proxy) || proxy.Scheme is not ("http" or "https" or "socks5") ||
             string.IsNullOrWhiteSpace(proxy.Host) || proxy.Port == 0 || proxy.AbsolutePath is not ("" or "/") || proxy.Query.Length > 0 || proxy.Fragment.Length > 0))
            throw new ArgumentException("上游代理必须是有效的 http://、https:// 或 socks5:// 地址，不能带路径、查询参数或片段。");
        if (Uri.TryCreate(UpstreamProxy, UriKind.Absolute, out var upstream) && upstream.Host.Equals("host.docker.container", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("宿主代理地址应使用 host.docker.internal，不能使用 host.docker.container。");
        if (!string.IsNullOrWhiteSpace(PipIndexUrl) &&
            (PipIndexUrl.Any(char.IsControl) || !Uri.TryCreate(PipIndexUrl.Trim(), UriKind.Absolute, out var index) || index.Scheme is not ("http" or "https")))
            throw new ArgumentException("pip 源必须是 http 或 https URL，或留空使用官方源。");
    }
}
