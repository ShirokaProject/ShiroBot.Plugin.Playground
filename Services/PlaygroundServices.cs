using System.Text.Json.Nodes;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Playground.Services;

/// <summary>General sandbox services. Any plugin may import this contract or call its JSON endpoints.</summary>
[PluginContract]
public static partial class PlaygroundServices
{
    [PluginService("playground.*")]
    public static partial PluginServiceFamily<SandboxCall, SandboxReply, SandboxServiceInfo> Operations { get; }
}

public sealed record SandboxServiceInfo(string Description, JsonObject Parameters, string Protocol = "context-v1");
public sealed record SandboxCall(JsonObject Arguments, SandboxContext Context);
public sealed record SandboxContext(string Platform, string? InstanceId, string ChannelType, string ChannelId,
    string? MessageId, string? SenderId, bool IsGroup, bool Proactive, string? TaskId = null,
    IReadOnlyList<SandboxFile>? Files = null);
public sealed record SandboxFile(string FileId, string FileName, string Mime, long Bytes, string LocalPath);
public sealed record SandboxAttachment(string LocalPath, string FileName, string Mime = "application/octet-stream");
public sealed record SandboxReply(string Content, IReadOnlyList<SandboxAttachment>? Files = null);
