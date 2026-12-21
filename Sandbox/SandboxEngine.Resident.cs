namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private readonly TimeProvider _time;
    private EgressLease? _egress;
    private string? _worker;
    private string? _workerTask;
    private string? _residentImage;
    private (string Proxy, string PipIndex, double Cpus, int Memory) _residentSettings;
    private DateTimeOffset _lastActivity;
    private bool _disposed;
    private bool _residentUnusable;

    private async Task BeforeWorkspaceAsync(string task, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_residentUnusable) await CloseResidentAsync().ConfigureAwait(false);
        var settings = _config();
        if (_egress is not null && (_residentImage != RuntimeImage || _residentSettings != (settings.UpstreamProxy.Trim(), settings.PipIndexUrl.Trim(), settings.CpuCores, settings.MemoryMib) ||
            _time.GetUtcNow() - _lastActivity >= TimeSpan.FromSeconds(settings.ContainerIdleSeconds)))
            await CloseResidentAsync().ConfigureAwait(false);
        if (_workerTask is not null && (_workerTask != task || !Directory.Exists(Path.Combine(Store.Temporary, task)) ||
            Store.Records().Any(record => record.Job == task && Store.Expired(record))))
            await CloseWorkerAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private async Task<string> ResidentContainerAsync(Workspace workspace, CancellationToken ct)
    {
        if (_egress is not null)
        {
            string[] names = _worker is null ? [_egress.Proxy] : [_worker, _egress.Proxy];
            var state = await DockerAsync(["inspect", "--format", "{{.State.Running}}", .. names], 10, ct, check: false).ConfigureAwait(false);
            var running = state.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (state.ExitCode != 0 || running.Length != names.Length || running.Any(value => value != "true"))
                await CloseResidentAsync().ConfigureAwait(false);
            else if (_worker is not null) return _worker;
        }
        if (_egress is null)
        {
            _egress = await OpenEgressAsync("shirobot-playground-" + Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
            var settings = _config();
            _residentSettings = (settings.UpstreamProxy.Trim(), settings.PipIndexUrl.Trim(), settings.CpuCores, settings.MemoryMib);
            _residentImage = RuntimeImage;
        }
        _worker = "shirobot-playground-" + Guid.NewGuid().ToString("N");
        _workerTask = workspace.Id;
        var arguments = BaseContainerArguments(_worker, workspace.Id);
        arguments.Insert(1, "-d");
        arguments.AddRange([.. EgressArguments(_egress.Network),
            "--mount", DockerHost.BindMount(workspace.Directory, "/workspace"),
            "--mount", DockerHost.BindMount(Store.Permanent, "/permanent", readOnly: true),
            "--mount", DockerHost.BindMount(RuntimeScript("Playground.Runner.py", "runner"), "/sandbox_runner.py", readOnly: true),
            "--entrypoint", "/usr/local/bin/python", RuntimeImage, "-c", "import signal; signal.pause()"]);
        await DockerAsync(arguments, 20, ct).ConfigureAwait(false);
        await UpdateWorkerLimitsAsync(ct).ConfigureAwait(false);
        return _worker;
    }

    private async Task CloseWorkerAsync()
    {
        if (_worker is null) return;
        var removed = await DockerAsync(["rm", "-f", _worker], 20, CancellationToken.None, check: false).ConfigureAwait(false);
        if (removed.ExitCode != 0)
        {
            var remaining = await DockerAsync(["ps", "-aq", "--filter", "name=^/" + _worker + "$"], 10, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(remaining.Output)) throw new IOException("无法停止原任务容器，请检查 Docker 后重试。");
        }
        _worker = null;
        _workerTask = null;
    }

    private async Task CloseResidentAsync()
    {
        // Keep the lease if removal fails; never launch a second task over budget.
        _residentUnusable = true;
        await CloseWorkerAsync().ConfigureAwait(false);
        if (_egress is not null)
        {
            await _egress.DisposeAsync().ConfigureAwait(false);
            _egress = null;
            _residentImage = null;
        }
        _residentUnusable = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_isWorker) { await DisposePoolAsync().ConfigureAwait(false); return; }
        await _slot.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await CloseResidentAsync().ConfigureAwait(false); }
        finally { _slot.Release(); }
    }
}
