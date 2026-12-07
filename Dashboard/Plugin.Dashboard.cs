using System.Text.Json;
using ShiroBot.SDK.Dashboard;

namespace ShiroBot.Plugin.Playground;

public sealed partial class Plugin
{
    private void RegisterDashboard() => Context.Lifetime.Track(Context.Dashboard.AddPage("playground", "Playground", RenderDashboardAsync,
        icon: "terminal", description: "Linux 沙盒、永久环境和存储管理", order: 25));

    private async Task<UiNode> RenderDashboardAsync(DashboardContext page, CancellationToken ct)
    {
        UiNode status;
        IReadOnlyList<string> environments = ["default"];
        try
        {
            var value = await _engine.StatusAsync(ct).ConfigureAwait(false);
            environments = _engine.Store.Environments();
            status = Ui.Card("运行状态", Ui.Row(
                Ui.Metric("CPU / 内存", $"{Settings.CpuCores} 核 / {Settings.MemoryMiB} MiB"),
                Ui.Metric("存储", $"{value["used_bytes"]!.GetValue<long>() / 1048576d:0.0} MiB / {Settings.StorageGiB} GiB"),
                Ui.Metric("临时任务", value["temporary_tasks"]!.ToJsonString(), $"{Settings.RetentionHours} 小时后自动回收")),
                Ui.Text(Settings.AllowEveryone ? "聊天调用：所有人可用" : "聊天调用：仅管理员"),
                Ui.Text("永久环境：" + string.Join("、", environments)),
                Ui.Text("Bash / Python / Node.js / ffmpeg；联网仅限代理转发公网 HTTP(S)，禁止宿主及内网访问。"),
                _lastError is { Length: > 0 } error ? Ui.Notice(error, "warning") : null,
                Ui.Button("refresh", "刷新", (_, _) => Task.FromResult(DashboardResult.Done())),
                Ui.Button("cleanup", "清理到期临时任务", async (_, token) => await DashboardActionAsync(async () =>
                    $"已清理 {await _engine.CleanupAsync(token).ConfigureAwait(false)} 个临时任务；永久区已保留。").ConfigureAwait(false)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { status = Ui.Notice("沙盒暂不可用：" + ex.Message, "warning"); }

        return Ui.Column(status,
            Ui.Card("运行 Shell 命令", Ui.Text("独立管理任务；文件保留 24 小时。系统和永久区只读，临时工具可安装到 $HOME。"),
                Ui.Form("shell").Text("environment", "Python 环境", value: "default")
                    .TextArea("command", "Bash 命令", required: true, maxLength: 200000, value: "uname -a; python --version; node --version; ffmpeg -version | head -n 1")
                    .Submit("执行", async (form, _, token) => await DashboardActionAsync(async () =>
                    {
                        var result = await _engine.ExecuteAsync("dashboard", Guid.NewGuid().ToString("N"), "exec", form.Get<string>("command"), [], form.Get<string>("environment"),
                            Settings.TimeoutSeconds, [], [], () => Context.CreateTempDirectory(TimeSpan.FromHours(1)).Path, token).ConfigureAwait(false);
                        return result.Result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    }).ConfigureAwait(false))),
            Ui.Card("试运行 Python", Ui.Text("使用独立管理任务，不向聊天发送消息。"),
                Ui.Form("run").Text("environment", "永久环境", value: "default").TextArea("code", "Python 代码", required: true, maxLength: 200000, value: "print(6 * 7)")
                    .Submit("运行", async (form, _, token) => await DashboardActionAsync(async () =>
                    {
                        var result = await _engine.ExecuteAsync("dashboard", Guid.NewGuid().ToString("N"), "run", form.Get<string>("code"), [], form.Get<string>("environment"),
                            Settings.TimeoutSeconds, [], [], () => Context.CreateTempDirectory(TimeSpan.FromHours(1)).Path, token).ConfigureAwait(false);
                        return result.Result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    }).ConfigureAwait(false))),
            Ui.Card("永久 Python 环境", Ui.Text("这里创建和安装的环境长期保留。聊天中的 python_install 只安装临时包。"),
                Ui.Form("create-env").Text("environment", "新环境名称", required: true, maxLength: 64, pattern: "^[A-Za-z0-9_-]+$")
                    .TextArea("packages", "初始 pip 包（每行一个，可留空）", maxLength: 6000)
                    .Submit("创建永久环境", async (form, _, token) => await DashboardActionAsync(() => _engine.MaintainEnvironmentAsync(form.Get<string>("environment")!,
                        PackageLines(form.Get<string>("packages")), true, token)).ConfigureAwait(false)),
                Ui.Form("install-permanent").Select("environment", "已有环境", environments.Where(name => name != "default").Select(name => (name, name)), required: true)
                    .TextArea("packages", "pip 包（每行一个）", required: true, maxLength: 6000)
                    .Submit("安装到永久环境", async (form, _, token) => await DashboardActionAsync(() => _engine.MaintainEnvironmentAsync(form.Get<string>("environment")!,
                        PackageLines(form.Get<string>("packages")), false, token)).ConfigureAwait(false))),
            Ui.Card("永久文件", Ui.Text("上传后脚本可通过 /permanent/files/<文件名> 读取。同名文件会拒绝上传。"),
                Ui.Upload("permanent-file", "上传永久文件", async (file, _, token) => await DashboardActionAsync(async () =>
                {
                    await _engine.UploadPermanentAsync(file.FileName, file.Content.ToArray(), token).ConfigureAwait(false);
                    return "已保存永久文件：" + file.FileName;
                }).ConfigureAwait(false), maxBytes: 20_000_000),
                Ui.Code(_engine.Store.Permanent)));
    }

    private static string[] PackageLines(string? value) => (value ?? "").Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    private static async Task<DashboardResult> DashboardActionAsync(Func<Task<string>> operation)
    {
        try { return DashboardResult.Done("操作完成") with { Details = await operation().ConfigureAwait(false), DetailsTitle = "Playground" }; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return DashboardResult.Error(ex.Message); }
    }
}
