using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.AiChatPlugin.Contracts;
using ShiroBot.Plugin.Playground.Sandbox;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Playground;

[BotPlugin("ShiroBot.Plugin.Playground", Name = "Playground", Version = "0.1.0", Author = "greepar",
    Description = "Python 沙盒：聊天附件处理、永久环境与临时任务自动回收。")]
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
        RegisterTools();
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
        if (!Settings.Enabled || !Allowed(Context, Settings, new ChatToolContext(message.Platform, message.InstanceId, message.Channel.Type.ToString(), message.Channel.Id,
            message.MessageId, message.Sender.Id, !message.IsDirect, false))) return;
        try { await Context.Message.ReplyAsync(message, (await _engine.StatusAsync(Context.Lifetime.Stopping).ConfigureAwait(false)).ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false); }
        catch (Exception ex) { await Context.Message.ReplyAsync(message, "Playground 暂不可用：" + ex.Message).ConfigureAwait(false); }
    });

    internal static bool Allowed(IBotContext context, PlaygroundConfig settings, ChatToolContext chat) => settings.Enabled && !chat.Proactive &&
        (settings.AllowEveryone || chat.InstanceId is { Length: > 0 } instance && chat.SenderId is { Length: > 0 } sender && context.IsAdmin(new UserReference(instance, sender)));

    private void RegisterTools()
    {
        var common = new JsonObject
        {
            ["environment"] = new JsonObject { ["type"] = "string", ["description"] = "default or an administrator-created permanent environment, e.g. main." },
            ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "1–300 seconds, capped by Playground settings." }
        };
        var run = (JsonObject)common.DeepClone();
        run["code"] = new JsonObject { ["type"] = "string", ["description"] = "Python code. Current directory is the task workspace. Permanent inputs are under /permanent/files." };
        run["file_ids"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Current-turn file_ids from get_input_files/http_fetch. Automatically copied into the task using their filenames." };
        run["output_files"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Task-relative files to return as file_ids for send_file. Include images/audio/files you want to deliver." };
        Add("python_run", "Run Python in an isolated Docker task. Automatically imports selected chat files and returns requested outputs as file_ids. Files and temporary packages persist across calls in the same reply.", run, ["code"], 100);
        var install = (JsonObject)common.DeepClone();
        install["packages"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "pip requirement names, e.g. numpy or pandas==2.3.0. Installs only into this task's temporary .packages directory." };
        Add("python_install", "Install temporary pip packages for this task. Administrator-created permanent environments are never modified.", install, ["packages"], 30);
        Add("python_status", "Show Python sandbox limits, storage, retention and permanent environments.", [], [], 5);
        Add("python_reset", "Reset this reply's temporary task and pip packages. Permanent environments and files are preserved.", [], [], 5);

        void Add(string name, string description, JsonObject properties, string[] required, int limit)
        {
            Context.Lifetime.Track(ChatTools.Tools.Provide(Context, name, (call, ct) => CallAsync(name, call, ct), new ChatToolInfo(description,
                new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = properties, ["required"] = new JsonArray(required.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) },
                name == "python_run" ? "需要计算、处理文件、绘图或生成音频时用 python_run。先 get_input_files 取得附件 file_id，然后直接传 file_ids，无需上传工具。使用原文件名读取；output_files 指定要返回的相对文件路径，返回的 file_id 用 send_file 发出，音频可 as_audio=true。依赖缺失先 python_install，再 python_run。单轮内文件与临时 pip 包会保留，下一轮是新任务；管理员永久环境可通过 environment 使用。不要把文件 Base64 塞进代码。" : null, limit)));
        }
    }

    private async Task<ChatToolResult> CallAsync(string name, ChatToolCall call, CancellationToken ct)
    {
        if (!Allowed(Context, Settings, call.Context)) return new("Playground 不允许本次调用；主动插话禁用，访问权限以插件设置为准。");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Context.Lifetime.Stopping);
        try
        {
            if (name == "python_status") return new((await _engine.StatusAsync(stop.Token).ConfigureAwait(false)).ToJsonString());
            var chat = call.Context;
            if (chat.TurnId is not { Length: 32 } turn) return new("请更新 AIChat，以提供本轮任务标识和附件接口。");
            var owner = JsonSerializer.Serialize(new { chat.Platform, chat.InstanceId, chat.ChannelType, chat.ChannelId, chat.SenderId });
            if (name == "python_reset") { await _engine.ResetAsync(owner, turn, stop.Token).ConfigureAwait(false); return new("本轮临时任务已重置；永久环境和永久文件已保留。"); }
            var args = call.Arguments;
            var environment = args["environment"]?.GetValue<string>();
            var timeout = args["timeout_seconds"]?.GetValue<int>() ?? Settings.TimeoutSeconds;
            var inputs = (chat.Files ?? []).Select(file => new InputFile(file.FileName, file.LocalPath, file.Bytes)).ToArray();
            var result = await _engine.ExecuteAsync(owner, turn, name == "python_install" ? "install" : "run", args["code"]?.GetValue<string>(),
                Strings(args, "packages"), environment, timeout, inputs, Strings(args, "output_files"), () => Context.CreateTempDirectory(TimeSpan.FromHours(1)).Path, stop.Token).ConfigureAwait(false);
            _lastError = null;
            return new(result.Result.ToJsonString(), Files: result.Files.Select(file => new ChatToolAttachment(file.Path, file.Name, file.Mime)).ToArray());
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
