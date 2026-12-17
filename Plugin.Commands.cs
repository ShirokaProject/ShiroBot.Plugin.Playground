using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShiroBot.Plugin.Playground.Services;
using ShiroBot.SDK.Models;

namespace ShiroBot.Plugin.Playground;

public sealed partial class Plugin
{
    internal static bool TryBareCommand(string text, out string command)
    {
        text = text.Trim();
        command = "";
        if (!text.StartsWith("#pl", StringComparison.OrdinalIgnoreCase) || text.Length > 3 && !char.IsWhiteSpace(text[3])) return false;
        command = text[3..].Trim();
        return true;
    }

    private async Task HandleBareCommandAsync(MessageEvent message)
    {
        if (!TryBareCommand(message.GetPlainText(), out var command)) return;
        var result = await BareCommandAsync(message, command, Context.Lifetime.Stopping).ConfigureAwait(false);
        if (result is not null) await Context.Message.ReplyAsync(message, result).ConfigureAwait(false);
    }

    // Shared across messages/restarts, scoped to this user and channel; expires after 24 idle hours by default.
    internal static (string Owner, string Turn) BareTask(MessageEvent message)
    {
        var owner = JsonSerializer.Serialize(new { message.Platform, message.InstanceId, ChannelType = message.Channel.Type.ToString(), ChannelId = message.Channel.Id, SenderId = message.Sender.Id, Source = "#pl" });
        return (owner, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)))[..32].ToLowerInvariant());
    }

    internal async Task<string?> BareCommandAsync(MessageEvent message, string command, CancellationToken ct)
    {
        var control = command.ToLowerInvariant();
        if (control is "on" or "off")
        {
            if (message.InstanceId is not { Length: > 0 } instance || !Context.IsAdmin(new UserReference(instance, message.Sender.Id))) return "仅管理员可以切换 #pl 裸命令。";
            var enabled = control == "on";
            Context.Config.SetValue("bare_commands_enabled", enabled);
            Settings.BareCommandsEnabled = enabled;
            return enabled ? "#pl 裸命令已开启。使用 #pl <Bash 命令> 执行；#pl reset 重置自己的临时任务。" : "#pl 裸命令已关闭。";
        }
        var context = new SandboxContext(message.Platform, message.InstanceId, message.Channel.Type.ToString(), message.Channel.Id,
            message.MessageId, message.Sender.Id, !message.IsDirect, false);
        if (!Allowed(Context, Settings, context)) return "Playground 未启用或你没有使用权限。";
        if (command.Length == 0) return $"#pl 裸命令：{(Settings.BareCommandsEnabled ? "开启" : "关闭")}\n#pl <Bash 命令> 执行\n#pl status [命令ID] 查看状态和输出\n#pl cancel <命令ID> 停止命令并保留文件\n#pl reset 最终兜底：清空自己的临时任务\n#pl on/off 管理员切换开关";
        var parts = command.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var management = parts[0].ToLowerInvariant();
        if (management is not ("status" or "cancel" or "reset") && !Settings.BareCommandsEnabled) return "#pl 裸命令已关闭，管理员可用 #pl on 开启。";
        try
        {
            var (owner, turn) = BareTask(message);
            if (management == "status")
            {
                if (parts.Length == 2) return (await _engine.ReadCommandAsync(owner, parts[1].Trim(), 0, ct).ConfigureAwait(false)).Result.ToJsonString();
                var status = await _engine.StatusAsync(ct).ConfigureAwait(false);
                status["commands"] = _engine.ListCommands(owner)["commands"]!.DeepClone();
                return status.ToJsonString();
            }
            if (management == "cancel") return parts.Length == 2
                ? (await _engine.ReadCommandAsync(owner, parts[1].Trim(), 1000, ct, cancel: true).ConfigureAwait(false)).Result.ToJsonString()
                : "用法：#pl cancel <命令ID>；停止该命令并保留文件。";
            if (control == "reset")
            {
                await _engine.ResetAsync(owner, turn, ct).ConfigureAwait(false);
                return "#pl 临时任务已中止并重置，永久环境和文件已保留。";
            }
            var run = await _engine.StartCommandAsync(owner, turn, "exec", command, [], null, Settings.TimeoutSeconds, [], [],
                () => Context.CreateTempDirectory(TimeSpan.FromHours(Settings.RetentionHours)).Path, 1000, ct).ConfigureAwait(false);
            var value = run.Result;
            if (value["state"]?.GetValue<string>() is "queued" or "running" or "cancelling")
                return $"命令：{value["command_id"]}\n状态：{value["state"]}\n{value["stdout"]}\n{value["stderr"]}\n#pl status {value["command_id"]} 查看输出；#pl cancel {value["command_id"]} 停止并保留文件。";
            var output = $"退出码：{value["exit_code"]}" + (value["timed_out"]?.GetValue<bool>() == true ? "（超时，文件已保留）" : "") +
                (value["error"] is not null ? "\n" + value["error"] : "") +
                "\n" + value["stdout"]?.GetValue<string>() + "\n" + value["stderr"]?.GetValue<string>();
            return output.Length > 6000 ? output[..6000] + "\n（输出已截断）" : output.TrimEnd();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or ArgumentException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { return "Playground 执行失败：" + ex.Message + (control == "reset" ? " 请检查 Docker 状态。" : " 请先查询状态或 cancel 指定命令；reset 会删除临时任务，仅作最终兜底。"); }
    }
}
