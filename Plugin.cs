using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using ShiroBot.Plugin.Playground.Services;
using ShiroBot.Plugin.Playground.Sandbox;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Playground;

[BotPlugin("ShiroBot.Plugin.Playground", Name = "Playground", Version = "0.3.6", Author = "greepar", GithubRepo = "ShirokaProject/ShiroBot.Plugin.Playground",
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

    protected override async Task OnConfigChangedAsync(PlaygroundConfig previous, PlaygroundConfig current, CancellationToken cancellationToken)
    {
        current.Validate();
        if (previous.StoragePath != current.StoragePath || previous.StatePath != current.StatePath || previous.DiskImagePath != current.DiskImagePath ||
            previous.DockerPath != current.DockerPath || previous.SandboxImage != current.SandboxImage)
            throw new ArgumentException("路径或镜像已保存，请重载 Playground 以应用；现有任务继续使用原运行环境。");
        await _engine.ApplyResourcesAsync(current, cancellationToken).ConfigureAwait(false);
    }

    protected override Task LoadAsync()
    {
        _engine = Context.Lifetime.Track(new SandboxEngine(Path.Combine(Context.PluginDirectory, "data"), () => Settings));
        RegisterServices();
        RegisterDashboard();
        _ = Context.Lifetime.Run(ct => CheckSandboxImageAsync(ct));
        Context.Lifetime.SetInterval(TimeSpan.FromDays(1), ct => CheckSandboxImageAsync(ct, force: true));
        Context.Lifetime.SetInterval(TimeSpan.FromSeconds(30), async ct =>
        {
            try { await _engine.CleanupAsync(ct).ConfigureAwait(false); _lastError = null; }
            catch (Exception ex) when (!ct.IsCancellationRequested) { _lastError = ex.Message; BotLog.Warning("[Playground] 清理失败：" + ex.Message); }
        });
        return Task.CompletedTask;
    }

    private async Task CheckSandboxImageAsync(CancellationToken ct, bool force = false)
    {
        try
        {
            await _engine.CheckImageUpdateAsync(ct, force).ConfigureAwait(false);
            if (_engine.ImageUpdateError is { } error) BotLog.Warning("[Playground] 镜像更新失败，继续使用本地镜像：" + error);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { BotLog.Warning("[Playground] 镜像检查失败：" + ex.Message); }
    }

    protected override void ConfigureRoutes()
    {
        AllCommands.MapWhen(message => TryBareCommand(message.GetPlainText(), out _), "#pl 沙盒命令、状态、重置和开关", HandleBareCommandAsync);
        AllCommands.MapExact("#playground", async message => {
        if (!Settings.Enabled || !Allowed(Context, Settings, new SandboxContext(message.Platform, message.InstanceId, message.Channel.Type.ToString(), message.Channel.Id,
            message.MessageId, message.Sender.Id, !message.IsDirect, false))) return;
        try { await Context.Message.ReplyAsync(message, (await _engine.StatusAsync(Context.Lifetime.Stopping).ConfigureAwait(false)).ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false); }
        catch (Exception ex) { await Context.Message.ReplyAsync(message, "Playground 暂不可用：" + ex.Message).ConfigureAwait(false); }
        });
    }

    internal static bool Allowed(IBotContext context, PlaygroundConfig settings, SandboxContext chat) => settings.Enabled && !chat.Proactive &&
        (settings.AllowEveryone || chat.InstanceId is { Length: > 0 } instance && chat.SenderId is { Length: > 0 } sender && context.IsAdmin(new UserReference(instance, sender)));

    private void RegisterServices()
    {
        var common = new JsonObject
        {
            ["environment"] = new JsonObject { ["type"] = "string", ["description"] = "default or an administrator-created permanent environment, e.g. main." },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "1–300 seconds, capped by Playground settings." },
            ["wait_ms"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 10000, ["description"] = "Wait up to this many milliseconds before returning a command ID and current output. Default 1000; 0 starts in background. The command continues after this tool returns." }
        };
        var run = (JsonObject)common.DeepClone();
        run["code"] = new JsonObject { ["type"] = "string", ["description"] = "Python code. Current directory is the task workspace. Permanent inputs are under /permanent/files." };
        run["output_files"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Task-relative files to return as file_ids for send_file. Include images/audio/files you want to deliver." };
        var shell = (JsonObject)run.DeepClone();
        shell.Remove("code");
        shell["command"] = new JsonObject { ["type"] = "string", ["description"] = "Bash script or command. Tools include curl, git, jq, zip/unzip, ffmpeg, Node.js/npm, C/C++ and Python. Root filesystem and permanent files are read-only; install temporary tools under $HOME (/workspace)." };
        shell["working_directory"] = new JsonObject { ["type"] = "string", ["description"] = "Existing task-relative directory, default '.'. Create it in an earlier command if needed. Inputs and output_files are always relative to the task root." };
        shell["operation"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("start", "status", "cancel", "list"), ["description"] = "Default start. status reads live stdout/stderr for command_id; cancel stops only that command without deleting files; list finds your commands across turns." };
        shell["command_id"] = new JsonObject { ["type"] = "string", ["description"] = "ID from a previous start or list. Required for status/cancel; remains valid across turns for this user/channel." };
        Add("exec", "Start and manage independent Bash commands. Files and installed dependencies are reused across messages for the same user/channel, retained for the configured idle period (default 24 hours after last use). Returns command_id, state and live stdout/stderr after a bounded wait; monitor with operation=status, command_id and wait_ms (up to 10000). operation=cancel stops only that command and preserves files/packages; operation=list finds your commands. Different users run in parallel; commands sharing a workspace queue to prevent file races. Public HTTP(S) uses the configured proxy. output_files returns completed attachments. RESET IS LAST RESORT and deletes your shared temporary workspace; never reset for queue waits, ordinary failures or cancellation.", shell, []);
        var monitor = new JsonObject { ["command_id"] = shell["command_id"]!.DeepClone(), ["wait_ms"] = common["wait_ms"]!.DeepClone() };
        Add("status", "Show resources and your command IDs without waiting for execution slots. With command_id, read its current state, stdout/stderr and completed files across turns. Use exec operation=cancel to stop one command while preserving files.", monitor, []);
        Add("reset", "LAST RESORT: clear this user's shared temporary workspace in the current channel only after command-specific status/cancel and retry cannot recover it. Cancels its running/queued commands and deletes files/packages retained from earlier messages. Permanent data and other users/channels are preserved. Never use for ordinary failures, waiting, proxy errors or cancelling one command. Does not restart Docker/host. If recovery fails, report it; do not repeatedly reset.", [], []);
        Add("run", "Start Python with a command_id and bounded wait. Poll via exec operation=status; cancel via exec operation=cancel. Files/packages are shared with Shell and reused across messages for this user/channel, retained for the configured idle period (default 24 hours after last use). output_files returns completed attachments. Reset deletes the shared temporary workspace and is a last resort.", run, ["code"]);
        var install = (JsonObject)common.DeepClone();
        install["packages"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "pip requirement names, e.g. numpy or pandas==2.3.0. Installs only into this task's temporary .packages directory." };
        Add("install", "Start temporary pip installation with a command_id and bounded wait. Installed packages are reused by this user's Shell/Python across messages in the same channel, retained for the configured idle period (default 24 hours after last use). Poll/cancel using exec operation=status/cancel. Permanent environments are never modified. Do not reset for ordinary failures or waits.", install, ["packages"]);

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
            var chat = call.Context;
            var owner = JsonSerializer.Serialize(new { chat.Platform, chat.InstanceId, chat.ChannelType, chat.ChannelId, chat.SenderId });
            var args = call.Arguments;
            var operation = name == "exec" ? args["operation"]?.GetValue<string>() ?? "start" : name;
            var wait = args["wait_ms"]?.GetValue<int>() ?? 1000;
            if (wait is < 0 or > 10000) throw new ArgumentException("wait_ms 应在 0–10000 之间。");
            if (name == "status" && args["command_id"] is null)
            {
                var status = await _engine.StatusAsync(stop.Token).ConfigureAwait(false);
                status["commands"] = _engine.ListCommands(owner)["commands"]!.DeepClone();
                return new(status.ToJsonString());
            }
            if (name is "exec" or "status" && operation is "status" or "cancel")
            {
                var commandId = args["command_id"]?.GetValue<string>() ?? throw new ArgumentException("请提供 command_id。");
                var value = await _engine.ReadCommandAsync(owner, commandId, wait, stop.Token, operation == "cancel").ConfigureAwait(false);
                return Reply(value);
            }
            if (name == "exec" && operation == "list") return new(_engine.ListCommands(owner).ToJsonString());
            if (name == "exec" && operation != "start") throw new ArgumentException("operation 应为 start/status/cancel/list。");
            if (chat.TaskId is not { Length: 32 } requestTask) return new("调用方必须提供有效的 context.task_id。");
            _ = WorkspaceStore.TaskId(owner, requestTask); // Validate the trusted request identity even though messages share a workspace.
            var turn = WorkspaceTurn(owner);
            if (name == "reset") { await _engine.ResetAsync(owner, turn, stop.Token).ConfigureAwait(false); return new("临时任务已重置；永久环境和永久文件已保留。"); }
            var environment = args["environment"]?.GetValue<string>();
            var timeout = args["timeout_seconds"]?.GetValue<int>() ?? Settings.TimeoutSeconds;
            var inputs = (chat.Files ?? []).Select(file => new InputFile(file.FileName, file.LocalPath, file.Bytes)).ToArray();
            var action = name;
            var result = await _engine.StartCommandAsync(owner, turn, action, args[action == "exec" ? "command" : "code"]?.GetValue<string>(),
                Strings(args, "packages"), environment, timeout, inputs, Strings(args, "output_files"), () => Context.CreateTempDirectory(TimeSpan.FromHours(Settings.RetentionHours)).Path, wait, stop.Token,
                args["working_directory"]?.GetValue<string>()).ConfigureAwait(false);
            _lastError = null;
            return Reply(result);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && ex is IOException or ArgumentException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        { _lastError = ex.Message; return new("Playground 执行失败：" + ex.Message + (name == "reset" ? " 重置失败，请报告故障并检查 Docker，不要反复重置。" : " 请查询命令状态或按 command_id 取消；reset 会删除任务，仅作最终兜底。")); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { return new("Playground 操作超时。请查询 command_id 的当前状态；不要轻易 reset。"); }
    }

    internal static string WorkspaceTurn(string owner) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes("playground.workspace.v1:" + owner)))[..32].ToLowerInvariant();

    private static SandboxReply Reply(RunResult result) => new(result.Result.ToJsonString(),
        Files: result.Files.Select(file => new SandboxAttachment(file.Path, file.Name, file.Mime)).ToArray());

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
