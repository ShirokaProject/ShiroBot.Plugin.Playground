namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private readonly SemaphoreSlim _resourceUpdates = new(1);
    private readonly SemaphoreSlim _limitUpdates = new(1);
    private readonly SemaphoreSlim _storageAdmission = new(1);
    private int _storageUsers;
    private TaskCompletionSource _storageIdle = CompletedSource();
    private double _cpuBudget;
    private int _memoryBudget, _parallelCount, _requestedParallelism;
    private string? _resourceError;
    private int _configuredStorageGiB, _pendingDiskGiB;

    // Docker accepts CPU limits in whole nanocpus. Round down to retain the total budget.
    private static decimal DockerCpuLimit(decimal cores) => decimal.Floor(cores * 1_000_000_000m) / 1_000_000_000m;
    private static string DockerCpuArgument(double cores) => cores.ToString("0.#########", System.Globalization.CultureInfo.InvariantCulture);

    private volatile int _workspaceCount = 1;
    private PlaygroundConfig WorkerSettings() => Allocation(_workspaceCount);

    // Command permits cap concurrency independently of the number of mounted workspaces.
    private async Task<WorkerSlot> AssignWorkspaceAsync(string id, CancellationToken ct)
    {
        await _resourceUpdates.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var worker = _workers.FirstOrDefault(w => w.Task == id) ?? _workers.First(w => !w.Busy);
            if (!worker.Busy)
            {
                worker.Task = id;
                try { await BalanceAsync(worker, ct).ConfigureAwait(false); }
                catch
                {
                    await RestoreBalanceAsync().ConfigureAwait(false);
                    throw;
                }
            }
            lock (_poolGate) worker.Commands++;
            return worker;
        }
        finally { _resourceUpdates.Release(); }
    }

    private async Task ReleaseWorkspaceAsync(WorkerSlot worker)
    {
        await _resourceUpdates.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_poolGate) worker.Commands--;
            if (!worker.Busy && _workers.Any(w => w.Busy))
                await RestoreBalanceAsync().ConfigureAwait(false);
        }
        finally { _resourceUpdates.Release(); }
    }

    private async Task RestoreBalanceAsync()
    {
        try { await BalanceAsync(null, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _resourceError = ex.Message; }
    }

    private async Task BalanceAsync(WorkerSlot? incoming, CancellationToken ct)
    {
        var active = _workers.Where(w => w.Busy || w == incoming).ToArray();
        if (active.Length == 0) return;
        // Drop idle leases before expanding the remaining containers.
        foreach (var idle in _workers.Except(active))
            if (idle.Engine._egress is not null) await idle.Engine.CloseResidentAsync().ConfigureAwait(false);
        if (active.Length == _workspaceCount && _resourceError is null) return;
        if (active.Length > _workspaceCount)
        {
            // A cgroup shrink below current usage can kill an unrelated running compiler.
            var bytes = Allocation(active.Length).MemoryMib * 1024L * 1024;
            foreach (var worker in active.Where(w => w.Busy))
            {
                var engine = worker.Engine;
                await engine._slot.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (engine._executing == 0 || engine._worker is not { } name) continue;
                    var probe = await engine.DockerAsync(["exec", name, "/bin/sh", "-c",
                        "read used < /sys/fs/cgroup/memory.current && test \"$used\" -lt \"$1\"", "check", bytes.ToString()],
                        5, ct, check: false).ConfigureAwait(false);
                    if (probe.ExitCode != 0)
                        throw new IOException("已有工作区内存占用过高或无法读取，请等待其命令结束后重试。");
                }
                finally { engine._slot.Release(); }
            }
        }
        _workspaceCount = active.Length;
        foreach (var worker in active)
        {
            var engine = worker.Engine;
            await engine._slot.WaitAsync(ct).ConfigureAwait(false);
            try { await engine.UpdateWorkerLimitsAsync(ct).ConfigureAwait(false); }
            finally { engine._slot.Release(); }
        }
    }

    private PlaygroundConfig Allocation(int slots)
    {
        var c = _config();
        return new PlaygroundConfig { Enabled = c.Enabled, AllowEveryone = c.AllowEveryone, BareCommandsEnabled = c.BareCommandsEnabled,
            DockerPath = c.DockerPath, SandboxImage = c.SandboxImage, PipIndexUrl = c.PipIndexUrl, UpstreamProxy = c.UpstreamProxy,
            ContainerIdleSeconds = c.ContainerIdleSeconds, CpuCores = (double)DockerCpuLimit((decimal)_cpuBudget / slots - 0.25m), MemoryMib = _memoryBudget / slots - 192,
            MaxConcurrentCommands = 1, StorageGib = c.StorageGib, StoragePath = c.StoragePath, DiskImagePath = c.DiskImagePath,
            StatePath = c.StatePath, RetentionHours = c.RetentionHours, ReserveMib = c.ReserveMib,
            MaxFileMib = c.MaxFileMib, TimeoutSeconds = c.TimeoutSeconds };
    }

    internal async Task ApplyResourcesAsync(PlaygroundConfig current, CancellationToken ct)
    {
        current.Validate();
        await _resourceUpdates.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (current.CpuCores / _parallelCount - 0.25 < 0.25 || current.MemoryMib / _parallelCount - 192 < 128)
                throw new ArgumentException("当前执行位数量下资源不足，请先减少并行数并等待已有命令完成，再降低总资源。");
            var oldCpu = _cpuBudget; var oldMemory = _memoryBudget;
            _cpuBudget = current.CpuCores; _memoryBudget = current.MemoryMib;
            try { foreach (var worker in _workers) await worker.Engine.UpdateWorkerLimitsAsync(ct).ConfigureAwait(false); }
            catch (Exception error)
            {
                _cpuBudget = oldCpu; _memoryBudget = oldMemory;
                var failures = new List<Exception>();
                foreach (var worker in _workers)
                    try { await worker.Engine.UpdateWorkerLimitsAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rollback) { worker.Engine._residentUnusable = true; failures.Add(rollback); }
                _resourceError = failures.Count == 0 ? error.Message : "资源更新失败，部分容器原限额恢复失败；容器需停止成功后才能复用。";
                throw new IOException(_resourceError, new AggregateException([error, .. failures]));
            }
            _requestedParallelism = current.MaxConcurrentCommands;
            if (_usesDiskImage && current.StorageGib != _configuredStorageGiB) _pendingDiskGiB = current.StorageGib;
            _configuredStorageGiB = current.StorageGib;
            _resourceError = null;
        }
        finally { _resourceUpdates.Release(); }
        await ResizeWhenIdleAsync().ConfigureAwait(false);
    }

    private async Task UpdateWorkerLimitsAsync(CancellationToken ct)
    {
        await _limitUpdates.WaitAsync(ct).ConfigureAwait(false);
        try
        {
        if (_worker is not { } name) return;
        var c = _config();
        var result = await DockerAsync(["update", "--cpus", DockerCpuArgument(c.CpuCores),
            "--memory", c.MemoryMib + "m", "--memory-swap", c.MemoryMib + "m", name], 15, ct, check: false).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var state = await DockerAsync(["inspect", "--format", "{{.State.Running}}", name], 10, ct, check: false).ConfigureAwait(false);
            if (state.ExitCode == 0 && state.Output.Trim() == "false") return;
            throw new IOException("无法确认容器资源更新成功：" + result.Error[^Math.Min(1000, result.Error.Length)..]);
        }
        _residentSettings = (_residentSettings.Proxy, _residentSettings.PipIndex, c.CpuCores, c.MemoryMib);
        }
        finally { _limitUpdates.Release(); }
    }

    private async Task ResizeWhenIdleAsync()
    {
        if (_requestedParallelism == _parallelCount && _pendingDiskGiB == 0 || _disposed || !await _resourceUpdates.WaitAsync(0).ConfigureAwait(false)) return;
        if (!await _dispatchGate.WaitAsync(0).ConfigureAwait(false)) { _resourceUpdates.Release(); return; }
        if (!await _storageAdmission.WaitAsync(0).ConfigureAwait(false)) { _dispatchGate.Release(); _resourceUpdates.Release(); return; }
        var reserved = 0; var changed = false;
        try
        {
            var previous = _workers;
            lock (_poolGate)
            {
                if (_disposed || previous.Any(w => w.Busy) || _recoveries != 0 || _storageUsers != 0) return;
                for (; reserved < previous.Length; reserved++) if (!_available.Wait(0)) break;
            }
            if (reserved != previous.Length) return;
            if (_pendingDiskGiB > 0)
            {
                await StorageAsync(_shutdown.Token).ConfigureAwait(false);
                if (DiskCapacity() >= _pendingDiskGiB * 1073741824L) _pendingDiskGiB = 0;
            }
            if (_requestedParallelism == _parallelCount && _pendingDiskGiB == 0) { _resourceError = null; return; }
            foreach (var worker in previous) await worker.Engine.CloseResidentAsync().ConfigureAwait(false);
            if (_pendingDiskGiB > 0)
            {
                await GrowDiskAsync(_pendingDiskGiB).ConfigureAwait(false);
                if (DiskCapacity() < _pendingDiskGiB * 1073741824L) throw new IOException("映像扩容后容量校验失败，等待重试。");
                _pendingDiskGiB = 0;
            }
            var count = _requestedParallelism; var oldCount = _parallelCount;
            _parallelCount = count;
            try
            {
                var next = Enumerable.Range(0, count).Select(index => new WorkerSlot(new SandboxEngine(
                    Path.Combine(_data, "workers", index.ToString()), WorkerSettings, _process, _queueTimeout, _time, this))).ToArray();
                lock (_poolGate) _workers = next;
                _available.Release(count); changed = true; _resourceError = null;
            }
            catch { _parallelCount = oldCount; throw; }
        }
        catch (Exception ex) { _resourceError = ex.Message; }
        finally
        {
            if (!changed && reserved > 0) _available.Release(reserved);
            _storageAdmission.Release(); _dispatchGate.Release(); _resourceUpdates.Release();
        }
    }

    private async Task GrowDiskAsync(int gib)
    {
        if (DiskCapacity() >= gib * 1073741824L) return;
        var image = DiskImage();
        _storageReady = false;
        var detached = await _process.RunAsync("/usr/bin/hdiutil", ["detach", Store.Root], null, 30, _shutdown.Token).ConfigureAwait(false);
        if (detached.ExitCode != 0) throw new IOException("磁盘扩容等待卸载失败，原磁盘仍保留：" + detached.Error);
        try
        {
            var grown = await _process.RunAsync("/usr/bin/hdiutil", ["resize", "-size", gib + "g", image], null, 90, _shutdown.Token).ConfigureAwait(false);
            if (grown.ExitCode != 0) throw new IOException("磁盘映像扩容失败：" + grown.Error);
        }
        finally
        {
            var mounted = await _process.RunAsync("/usr/bin/hdiutil", ["attach", image, "-mountpoint", Store.Root, "-nobrowse", "-owners", "on"], null, 30, CancellationToken.None).ConfigureAwait(false);
            _storageReady = mounted.ExitCode == 0;
            if (!_storageReady) throw new IOException("磁盘扩容后重新挂载失败，文件仍在映像中：" + mounted.Error);
        }
    }

    private string DiskImage() => string.IsNullOrWhiteSpace(_config().DiskImagePath) ? Path.Combine(_data, "storage.sparsebundle") : Path.GetFullPath(_config().DiskImagePath);

    private long DiskCapacity()
    {
        var info = Path.Combine(DiskImage(), "Info.plist");
        if (!File.Exists(info)) throw new IOException("无法读取映像实际容量；自动扩容需要 APFS sparsebundle，当前映像未修改。");
        var document = System.Xml.Linq.XDocument.Load(info);
        var size = document.Descendants("key").FirstOrDefault(key => key.Value == "size")?.NextNode as System.Xml.Linq.XElement;
        return size is { Name.LocalName: "integer" } && long.TryParse(size.Value, out var bytes) && bytes > 0 ? bytes
            : throw new IOException("磁盘映像容量信息无效，映像未修改。");
    }

    private async Task<IDisposable> UseStorageAsync(CancellationToken ct)
    {
        await _storageAdmission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_poolGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_storageUsers++ == 0) _storageIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return new StorageUse(this);
        }
        finally { _storageAdmission.Release(); }
    }

    private sealed class StorageUse(SandboxEngine engine) : IDisposable
    {
        public void Dispose()
        {
            lock (engine._poolGate) { if (--engine._storageUsers == 0) engine._storageIdle.TrySetResult(); }
            if (engine._requestedParallelism != engine._parallelCount || engine._pendingDiskGiB > 0) _ = engine.ResizeWhenIdleAsync();
        }
    }
}
