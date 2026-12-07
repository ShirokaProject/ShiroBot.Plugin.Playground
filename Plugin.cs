using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground.Services;
using ShiroBot.Plugin.Playground.Sandbox;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Playground;

[BotPlugin("ShiroBot.Plugin.Playground", Name = "Playground", Version = "0.2.1", Author = "greepar",
    Description = "Linux 沙盒：Shell、Python、文件和媒体处理，支持永久环境与临时任务回收。")]
public sealed partial class Plugin : PluginBase<PlaygroundConfig>, IPluginActionProvider
{
    private SandboxEngine _engine = null!;
    private string? _lastError;

    protected override Task OnConfigLoadedAsync(PlaygroundConfig config, CancellationToken cancellationToken)
    {
        config.Validate();
        return Task.CompletedTask;
    }

    protected override Task OnConfigChangedAsync(PlaygroundConfig previous, PlaygroundConfig current, CancellationToken cancellationToken)
    {
        current.Validate();
        if (previous.StoragePath != current.StoragePath || previous.StatePath != current.StatePath || previous.DiskImagePath != current.DiskImagePath ||
            previous.DockerPath != current.DockerPath || previous.SandboxImage != current.SandboxImage)
            throw new ArgumentException("路径或镜像已保存，请重载 Playground 以应用；现有任务继续使用原运行环境。");
        return Task.CompletedTask;
    }

    protected override Task LoadAsync()
    {
        _engine = new SandboxEngine(Path.Combine(Context.PluginDirectory, "data"), () => Settings);
        RegisterServices();
        RegisterDashboard();
        Context.Lifetime.SetInterval(TimeSpan.FromSeconds(30), async ct =>
        {
            try { await _engine.CleanupAsync(ct).ConfigureAwait(false); _lastError = null; }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _lastError = ex.Message; BotLog.Warning("[Playground] 清理失败：" + ex.Message); }
        });
        return Task.CompletedTask;
    }

    protected override void ConfigureRoutes() => AllCommands.MapExact("#playground", async message =>
    {
        if (!Settings.Enabled || !Allowed(Context, Settings, new SandboxContext(message.Platform, message.InstanceId, message.Channel.Type.ToString(), message.Channel.Id,
            message.MessageId, message.Sender.Id, !message.IsDirect, false))) return;
        try { await Context.Message.ReplyAsync(message, (await _engine.StatusAsync(Context.Lifetime.Stopping).ConfigureAwait(false)).ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false); }
        catch (Exception ex) { await Context.Message.ReplyAsync(message, "Playground 暂不可用：" + ex.Message).ConfigureAwait(false); }
    });

    internal static bool Allowed(IBotContext context, PlaygroundConfig settings, SandboxContext chat) => settings.Enabled && !chat.Proactive &&
        (settings.AllowEveryone || chat.InstanceId is { Length: > 0 } instance && chat.SenderId is { Length: > 0 } sender && context.IsAdmin(new UserReference(instance, sender)));

    private void RegisterServices()
    {
        var common = new JsonObject
        {
            ["environment"] = new JsonObject { ["type"] = "string", ["description"] = "default or an administrator-created permanent environment, e.g. main." },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "1–300 seconds, capped by Playground settings." }
        };
        var run = (JsonObject)common.DeepClone();
        run["code"] = new JsonObject { ["type"] = "string", ["description"] = "Python code. Current directory is the task workspace. Permanent inputs are under /permanent/files." };
        run["output_files"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Task-relative files to return as file_ids for send_file. Include images/audio/files you want to deliver." };
        var shell = (JsonObject)run.DeepClone();
        shell.Remove("code");
        shell["command"] = new JsonObject { ["type"] = "string", ["description"] = "Bash script or command. Tools include curl, git, jq, zip/unzip, ffmpeg, Node.js/npm, C/C++ and Python. Root filesystem and permanent files are read-only; install temporary tools under $HOME (/workspace)." };
        shell["working_directory"] = new JsonObject { ["type"] = "string", ["description"] = "Existing task-relative directory, default '.'. Create it in an earlier command if needed. Inputs and output_files are always relative to the task root." };
        Add("exec", "Execute Bash in an isolated Linux task. Files and dependencies persist for the same task ID; each call starts a fresh process. Public HTTP(S) uses the configured proxy. Host/private networks and direct internet sockets are blocked. Inputs arrive through context.files; output_files selects returned snapshots.", shell, ["command"]);
        Add("status", "Show sandbox resources, storage, network policy and permanent environments.", [], []);
        Add("reset", "Reset this task's temporary files and dependencies. Permanent environments and files are preserved.", [], []);
        Add("run", "Run Python in an isolated Docker task. Inputs arrive through context.files; output_files selects returned snapshots. Files and temporary packages persist for the same task ID.", run, ["code"]);
        var install = (JsonObject)common.DeepClone();
        install["packages"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "pip requirement names, e.g. numpy or pandas==2.3.0. Installs only into this task's temporary .packages directory." };
        Add("install", "Install temporary pip packages for this task. Administrator-created permanent environments are never modified.", install, ["packages"]);

        void Add(string name, string description, JsonObject properties, string[] required)
        {
            Context.Lifetime.Track(PlaygroundServices.Operations.Provide(Context, name, (call, ct) => CallAsync(name, call, ct), new SandboxServiceInfo(description,
                new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = properties, ["required"] = new JsonArray(required.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) })));
        }
    }

    private async Task<SandboxReply> CallAsync(string name, SandboxCall call, CancellationToken ct)
    {
        if (!Allowed(Context, Settings, call.Context)) return new("Playground 不允许本次调用；主动插话禁用，访问权限以插件设置为准。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Context.Lifetime.Stopping);
        try
        {
            if (name == "status") return new((await _engine.StatusAsync(stop.Token).ConfigureAwait(false)).ToJsonString());
            var chat = call.Context;
            if (chat.TaskId is not { Length: 32 } turn) return new("调用方必须提供有效的 context.task_id。");
            var owner = JsonSerializer.Serialize(new { chat.Platform, chat.InstanceId, chat.ChannelType, chat.ChannelId, chat.SenderId });
            if (name == "reset") { await _engine.ResetAsync(owner, turn, stop.Token).ConfigureAwait(false); return new("临时任务已重置；永久环境和永久文件已保留。"); }
            var args = call.Arguments;
            var environment = args["environment"]?.GetValue<string>();
            var timeout = args["timeout_seconds"]?.GetValue<int>() ?? Settings.TimeoutSeconds;
            var inputs = (chat.Files ?? []).Select(file => new InputFile(file.FileName, file.LocalPath, file.Bytes)).ToArray();
            var action = name;
            var result = await _engine.ExecuteAsync(owner, turn, action, args[action == "exec" ? "command" : "code"]?.GetValue<string>(),
                Strings(args, "packages"), environment, timeout, inputs, Strings(args, "output_files"), () => Context.CreateTempDirectory(TimeSpan.FromHours(1)).Path, stop.Token,
                args["working_directory"]?.GetValue<string>()).ConfigureAwait(false);
            _lastError = null;
            return new(result.Result.ToJsonString(), Files: result.Files.Select(file => new SandboxAttachment(file.Path, file.Name, file.Mime)).ToArray());
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && ex is IOException or ArgumentException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        { _lastError = ex.Message; return new("Playground 执行失败：" + ex.Message); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { return new("Playground 执行超时，当前容器已终止。"); }
    }

    private static string[] Strings(JsonObject args, string name) => args[name] is null ? [] : args[name] is JsonArray values
        ? values.Select(value => value?.GetValue<string>() ?? throw new ArgumentException(name + " 不能包含空值。")).ToArray()
        : throw new ArgumentException(name + " 必须是字符串数组。");

    public IReadOnlyList<PluginActionDescriptor> Actions { get; } = [new("status", "沙盒状态"), new("cleanup", "清理到期临时任务", "永久环境和永久文件保留。")];
    public async Task<PluginActionResult> ExecuteActionAsync(string actionId, CancellationToken cancellationToken = default)
    {
        try
        {
            return actionId switch
            {
                "status" => new(true, "沙盒状态") { Details = (await _engine.StatusAsync(cancellationToken).ConfigureAwait(false)).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) },
                "cleanup" => new(true, $"已清理 {await _engine.CleanupAsync(cancellationToken).ConfigureAwait(false)} 个临时任务。", true),
                _ => new(false, "未知操作。")
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) { return new(false, ex.Message); }
    }
}
