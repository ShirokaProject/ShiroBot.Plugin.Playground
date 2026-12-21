using System.Text;
using System.Text.Json.Nodes;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private readonly bool _isWorker;
    private readonly Lock _poolGate = new();
    private readonly SemaphoreSlim _prepareGate = new(1);
    private readonly SemaphoreSlim _dispatchGate = new(1);
    private readonly SemaphoreSlim _disposeGate = new(1);
    private bool _poolCleaned;
    private readonly Dictionary<string, SemaphoreSlim> _taskGates = [];
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _pending = [];
    private readonly HashSet<string> _poolResetting = [];
    private readonly Dictionary<string, CommandJob> _jobs = [];
    private readonly CancellationTokenSource _shutdown = new();
    private WorkerSlot[] _workers = [];
    private SemaphoreSlim _available = null!;
    private Action<string, string>? _progress;
    private int _recoveries;
    private TaskCompletionSource _recoveryIdle = CompletedSource();

    private sealed class WorkerSlot(SandboxEngine engine)
    {
        internal SandboxEngine Engine { get; } = engine;
        internal bool Busy;
        internal string? Task;
    }

    private void InitializeCommandPool()
    {
        var count = _config().MaxConcurrentCommands;
        _cpuBudget = _config().CpuCores; _memoryBudget = _config().MemoryMib; _parallelCount = _requestedParallelism = count;
        _configuredStorageGiB = _config().StorageGib;
        _available = new(count);
        _workers = Enumerable.Range(0, count).Select(index => new WorkerSlot(new SandboxEngine(
            Path.Combine(_data, "workers", index.ToString()), WorkerSettings, _process, _queueTimeout, _time, this))).ToArray();
    }

    private static TaskCompletionSource CompletedSource() { var value = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); value.SetResult(); return value; }

    private async Task EnsurePoolPreparedAsync(CancellationToken ct)
    {
        await _prepareGate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(_disposed, this); await PrepareAsync(ct).ConfigureAwait(false); }
        finally { _prepareGate.Release(); }
    }

    private async Task<RunResult> ExecuteManagedAsync(string owner, string turn, string action, string? code, IReadOnlyList<string> packages,
        string? environment, int timeout, IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshots,
        CancellationToken caller, string? directory, CommandJob? job = null)
    {
        var id = WorkspaceStore.TaskId(owner, turn);
        using var storageUse = await UseStorageAsync(caller).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, _shutdown.Token);
        SemaphoreSlim taskGate;
        lock (_poolGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_poolResetting.Contains(id)) throw new IOException("当前任务正在重置，请稍后重试。");
            if (!_taskGates.TryGetValue(id, out taskGate!)) _taskGates[id] = taskGate = new(1);
            if (!_pending.TryGetValue(id, out var operations)) _pending[id] = operations = [];
            operations.Add(stop);
        }
        Store.Pin(id);
        WorkerSlot? worker = null;
        var taskEntered = false;
        try
        {
            await EnsurePoolPreparedAsync(stop.Token).ConfigureAwait(false);
            // Jobs remain observable/cancellable while queued. Synchronous callers keep a bounded queue wait.
            if (job is null)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                wait.CancelAfter(_queueTimeout);
                try
                {
                    await taskGate.WaitAsync(wait.Token).ConfigureAwait(false); taskEntered = true;
                    await AcquireWorkerAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                { throw new IOException("沙盒繁忙，排队已超时。请查询或取消自己的命令后重试；不要因此 reset。"); }
            }
            else
            {
                await taskGate.WaitAsync(stop.Token).ConfigureAwait(false); taskEntered = true;
                await AcquireWorkerAsync(stop.Token).ConfigureAwait(false);
            }
            lock (_poolGate)
            {
                worker = _workers.FirstOrDefault(w => !w.Busy && w.Task == id) ?? _workers.First(w => !w.Busy);
                worker.Busy = true; worker.Task = id;
                worker.Engine._progress = job is null ? null : job.Append;
            }
            job?.SetRunning();
            worker.Engine._executionImage = await ExecutionImageAsync(stop.Token).ConfigureAwait(false);
            worker.Engine._imageReady = true;
            return await worker.Engine.ExecuteAsync(owner, turn, action, code, packages, environment, timeout, inputs, outputs,
                snapshots, stop.Token, directory).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && !_shutdown.IsCancellationRequested)
        { throw new IOException("当前任务已被 reset 中止。"); }
        finally
        {
            if (worker is not null)
            {
                lock (_poolGate) { worker.Engine._progress = null; worker.Busy = false; }
                _available.Release();
            }
            if (taskEntered) taskGate.Release();
            lock (_poolGate)
            {
                _pending[id].Remove(stop);
                if (_pending[id].Count == 0) { _pending.Remove(id); if (!_poolResetting.Contains(id)) _taskGates.Remove(id); }
            }
            Store.Unpin(id);
            if (_requestedParallelism != _parallelCount || _pendingDiskGiB > 0) _ = ResizeWhenIdleAsync();
        }
    }

    private async Task AcquireWorkerAsync(CancellationToken ct)
    {
        await _dispatchGate.WaitAsync(ct).ConfigureAwait(false);
        try { await _available.WaitAsync(ct).ConfigureAwait(false); }
        finally { _dispatchGate.Release(); }
    }

    internal async Task<RunResult> StartCommandAsync(string owner, string turn, string action, string? code, IReadOnlyList<string> packages,
        string? environment, int timeout, IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshots,
        int waitMilliseconds, CancellationToken ct, string? directory = null)
    {
        _ = WorkspaceStore.TaskId(owner, turn);
        ct.ThrowIfCancellationRequested();
        if (waitMilliseconds is < 0 or > 10000) throw new ArgumentException("wait_ms 应在 0–10000 之间。");
        if (action is not ("exec" or "run" or "install")) throw new ArgumentException("未知的执行类型。");
        if (action is "exec" or "run" && (string.IsNullOrWhiteSpace(code) || code.Length > 200000)) throw new ArgumentException("脚本应包含 1–200000 个字符。");
        if (action == "install") Packages(packages);
        if (inputs.Count > 16 || outputs.Count > 16) throw new ArgumentException("一次最多传递 16 个文件。");
        CommandJob job;
        lock (_poolGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PruneJobs();
            if (_jobs.Count >= 1024 || _jobs.Values.Count(j => !j.Completion.IsCompleted) >= 64 ||
                _jobs.Values.Count(j => j.Owner == owner && !j.Completion.IsCompleted) >= 16)
                throw new IOException("命令队列已满，请查询或取消自己的命令后重试。");
            job = new(owner, turn, action, code, _shutdown.Token);
            _jobs.Add(job.Id, job);
        }
        // Lifetime belongs to the command, not the tool request that starts or polls it.
        _ = RunJobAsync(job, packages, environment, timeout, inputs, outputs, snapshots, directory);
        return await ReadCommandAsync(owner, job.Id, waitMilliseconds, ct).ConfigureAwait(false);
    }

    private async Task RunJobAsync(CommandJob job, IReadOnlyList<string> packages, string? environment, int timeout,
        IReadOnlyList<InputFile> inputs, IReadOnlyList<string> outputs, Func<string> snapshots, string? directory)
    {
        try
        {
            var result = await ExecuteManagedAsync(job.Owner, job.Turn, job.Action, job.Code, packages, environment, timeout,
                inputs, outputs, snapshots, job.Stop.Token, directory, job).ConfigureAwait(false);
            job.Finish(result);
        }
        catch (Exception ex) { job.Fail(ex); }
    }

    internal async Task<RunResult> ReadCommandAsync(string owner, string commandId, int waitMilliseconds, CancellationToken ct, bool cancel = false)
    {
        ct.ThrowIfCancellationRequested();
        if (waitMilliseconds is < 0 or > 10000) throw new ArgumentException("wait_ms 应在 0–10000 之间。");
        CommandJob job;
        lock (_poolGate)
        {
            if (!_jobs.TryGetValue(commandId, out job!) || job.Owner != owner) throw new ArgumentException("命令不存在或不属于当前调用者。");
        }
        if (cancel) await job.CancelAsync().ConfigureAwait(false);
        if (waitMilliseconds > 0)
        {
            try { await job.Completion.WaitAsync(TimeSpan.FromMilliseconds(waitMilliseconds), ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        return job.Snapshot();
    }

    internal JsonObject ListCommands(string owner)
    {
        lock (_poolGate)
        {
            PruneJobs();
            return new() { ["commands"] = new JsonArray(_jobs.Values.Where(j => j.Owner == owner).OrderByDescending(j => j.Created).Take(50)
                .Select(j => (JsonNode)j.Snapshot(summary: true).Result).ToArray()) };
        }
    }

    private void PruneJobs()
    {
        foreach (var job in _jobs.Values.Where(j => j.Completion.IsCompleted && j.Created < DateTimeOffset.UtcNow.AddHours(-_config().RetentionHours)).ToArray())
        { _jobs.Remove(job.Id); job.Stop.Dispose(); }
        foreach (var job in _jobs.Values.Where(j => j.Completion.IsCompleted).OrderBy(j => j.Created).Take(Math.Max(0, _jobs.Count - 1000)).ToArray())
        { _jobs.Remove(job.Id); job.Stop.Dispose(); }
    }

    private async Task<JsonObject> PoolStatusAsync(CancellationToken ct)
    {
        using var storageUse = await UseStorageAsync(ct).ConfigureAwait(false);
        // Storage preparation never waits for an execution slot or Docker network requests.
        await StorageAsync(ct).ConfigureAwait(false);
        var c = _config();
        int busy, queued;
        lock (_poolGate) { busy = _workers.Count(w => w.Busy); queued = _jobs.Values.Count(j => j.State == "queued"); }
        return new() { ["cpu_cores"] = _cpuBudget, ["memory_mib"] = _memoryBudget, ["storage_gib"] = c.StorageGib,
            ["used_bytes"] = Store.UsedBytes(), ["available_bytes"] = Store.AvailableBytes(), ["retention_hours"] = c.RetentionHours,
            ["temporary_tasks"] = Store.Records().Count, ["environments"] = new JsonArray(Store.Environments().Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
            ["container_user"] = Identity.DockerUser, ["allow_everyone"] = c.AllowEveryone, ["sandbox_image"] = c.SandboxImage, ["image_ready"] = _imageReady,
            ["image_update_error"] = ImageUpdateError,
            ["upstream_proxy_enabled"] = !string.IsNullOrWhiteSpace(c.UpstreamProxy), ["bare_commands_enabled"] = c.BareCommandsEnabled,
            ["container_idle_seconds"] = c.ContainerIdleSeconds, ["container_ready"] = _workers.Any(w => w.Engine._worker is not null),
            ["max_concurrent_commands"] = _workers.Length, ["running_commands"] = busy, ["queued_commands"] = queued,
            ["requested_concurrent_commands"] = _requestedParallelism, ["resource_update_error"] = _resourceError,
            ["pending_disk_growth_gib"] = _pendingDiskGiB,
            ["worker_cpu_cores"] = WorkerSettings().CpuCores, ["worker_memory_mib"] = WorkerSettings().MemoryMib,
            ["gateway_cpu_cores"] = 0.25, ["gateway_memory_mib"] = 192,
            ["execution"] = "independent command IDs; status/cancel do not queue behind execution",
            ["network"] = "public HTTP(S) proxy only; direct sockets, host and private destinations blocked" };
    }

    private async Task ResetManagedAsync(string owner, string turn, CancellationToken ct)
    {
        using var storageUse = await UseStorageAsync(ct).ConfigureAwait(false);
        var id = WorkspaceStore.TaskId(owner, turn);
        Task[] cancellations;
        SemaphoreSlim taskGate;
        lock (_poolGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_poolResetting.Add(id)) throw new IOException("当前任务正在重置。");
            if (_recoveries++ == 0) _recoveryIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellations = _pending.TryGetValue(id, out var ops) ? ops.Select(s => s.CancelAsync()).ToArray() : [];
            foreach (var job in _jobs.Values.Where(j => j.Owner == owner && j.Turn == turn && !j.Completion.IsCompleted)) _ = job.CancelAsync();
            if (!_taskGates.TryGetValue(id, out taskGate!)) _taskGates[id] = taskGate = new(1);
        }
        WorkerSlot? own = null;
        using var recoveryStop = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        recoveryStop.CancelAfter(TimeSpan.FromSeconds(60));
        ct = recoveryStop.Token;
        try
        {
            await Task.WhenAll(cancellations).ConfigureAwait(false);
            if (!await taskGate.WaitAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false))
                throw new IOException("当前任务取消未完成，请检查 Docker；其他任务未重置。");
            try
            {
                await StorageAsync(ct).ConfigureAwait(false);
                lock (_poolGate)
                {
                    own = _workers.FirstOrDefault(w => !w.Busy && w.Task == id);
                    if (own is not null) { if (_available.Wait(0)) own.Busy = true; else own = null; }
                }
                // A dedicated recovery controller never waits for another user's execution slot.
                var recovery = own?.Engine ?? new SandboxEngine(Path.Combine(_data, "recovery"), _config, _process, _queueTimeout, _time, this);
                await recovery.ResetAsync(owner, turn, ct).ConfigureAwait(false);
            }
            finally { taskGate.Release(); }
        }
        finally
        {
            lock (_poolGate)
            {
                if (own is not null) own.Busy = false;
                _poolResetting.Remove(id);
                if (!_pending.ContainsKey(id)) _taskGates.Remove(id);
                if (--_recoveries == 0) _recoveryIdle.TrySetResult();
            }
            if (own is not null) _available.Release();
        }
    }

    private async Task<int> CleanupPoolAsync(CancellationToken ct)
    {
        using var storageUse = await UseStorageAsync(ct).ConfigureAwait(false);
        await StorageAsync(ct).ConfigureAwait(false);
        var removed = 0;
        // Reserve only idle slots; busy commands and status/cancel remain independent.
        foreach (var worker in _workers)
        {
            lock (_poolGate) { if (!_workers.Contains(worker) || worker.Busy || !_available.Wait(0)) continue; worker.Busy = true; }
            try { removed += await worker.Engine.CleanupAsync(ct).ConfigureAwait(false); }
            finally { lock (_poolGate) worker.Busy = false; _available.Release(); }
        }
        await ResizeWhenIdleAsync().ConfigureAwait(false);
        return removed;
    }

    private async Task<string> MaintainPoolEnvironmentAsync(string environment, IReadOnlyList<string> packages, bool create, CancellationToken ct)
    {
        using var storageUse = await UseStorageAsync(ct).ConfigureAwait(false);
        await _dispatchGate.WaitAsync(ct).ConfigureAwait(false);
        var reserved = 0;
        try
        {
            for (; reserved < _workers.Length; reserved++) await _available.WaitAsync(ct).ConfigureAwait(false);
            await EnsurePoolPreparedAsync(ct).ConfigureAwait(false);
            var image = await ExecutionImageAsync(ct).ConfigureAwait(false);
            foreach (var worker in _workers) await worker.Engine.CloseResidentAsync().ConfigureAwait(false);
            await using var maintenance = new SandboxEngine(Path.Combine(_data, "maintenance"), () => Allocation(1), _process, _queueTimeout, _time, this);
            maintenance._executionImage = image;
            maintenance._imageReady = true;
            return await maintenance.MaintainEnvironmentAsync(environment, packages, create, ct).ConfigureAwait(false);
        }
        finally { if (reserved > 0) _available.Release(reserved); _dispatchGate.Release(); }
    }

    private async ValueTask DisposePoolAsync()
    {
        await _disposeGate.WaitAsync().ConfigureAwait(false);
        try
        {
        lock (_poolGate) { if (_poolCleaned) return; _disposed = true; }
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _imageGate.WaitAsync().ConfigureAwait(false);
        _imageGate.Release();
        await _recoveryIdle.Task.ConfigureAwait(false);
        await _storageIdle.Task.ConfigureAwait(false);
        await _resourceUpdates.WaitAsync().ConfigureAwait(false);
        await _dispatchGate.WaitAsync().ConfigureAwait(false);
        // Acquiring every slot drains synchronous and asynchronous work before removing resources.
        for (var index = 0; index < _workers.Length; index++) await _available.WaitAsync().ConfigureAwait(false);
        try
        {
            var failures = new List<Exception>();
            foreach (var worker in _workers)
                try { await worker.Engine.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            if (failures.Count > 0) throw new AggregateException("部分执行位清理失败，可重试卸载清理。", failures);
            _poolCleaned = true;
        }
        finally { _available.Release(_workers.Length); _dispatchGate.Release(); _resourceUpdates.Release(); }
        }
        finally { _disposeGate.Release(); }
    }

    private void StreamProgress(string line)
    {
        try
        {
            var value = JsonNode.Parse(line);
            if (value?["stream"]?.GetValue<string>() is "stdout" or "stderr" && value["text"]?.GetValue<string>() is { } text)
                _progress?.Invoke(value["stream"]!.GetValue<string>(), text);
        }
        catch (System.Text.Json.JsonException) { }
    }

    private sealed class CommandJob(string owner, string turn, string action, string? code, CancellationToken stopping)
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _stdout = new(), _stderr = new();
        private RunResult? _result;
        private string? _error;
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal string Owner { get; } = owner;
        internal string Turn { get; } = turn;
        internal string Action { get; } = action;
        internal string? Code { get; } = code;
        internal DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        internal Task Completion => _done.Task;
        internal string State { get { lock (_gate) return _state; } }
        private string _state = "queued";
        private bool _truncated;
        private DateTimeOffset? _started, _finished;
        internal void SetRunning() { lock (_gate) { _started = DateTimeOffset.UtcNow; if (_state != "cancelling") _state = "running"; } }
        internal void Append(string stream, string text)
        {
            lock (_gate)
            {
                var buffer = stream == "stdout" ? _stdout : _stderr;
                buffer.Append(text);
                if (buffer.Length > 16000) { buffer.Remove(0, buffer.Length - 16000); _truncated = true; }
            }
        }
        internal async Task CancelAsync()
        {
            lock (_gate) { if (_done.Task.IsCompleted) return; _state = "cancelling"; }
            await Stop.CancelAsync().ConfigureAwait(false);
        }
        internal void Finish(RunResult result)
        {
            lock (_gate)
            {
                _result = result;
                _state = Stop.IsCancellationRequested ? "cancelled" : result.Result["timed_out"]?.GetValue<bool>() == true ? "timed_out" : "completed";
                _finished = DateTimeOffset.UtcNow;
                _done.TrySetResult();
            }
        }
        internal void Fail(Exception error)
        {
            lock (_gate) { _error = Stop.IsCancellationRequested && error is OperationCanceledException ? null : error.Message; _state = Stop.IsCancellationRequested ? "cancelled" : "failed"; _finished = DateTimeOffset.UtcNow; _done.TrySetResult(); }
        }
        internal RunResult Snapshot(bool summary = false)
        {
            lock (_gate)
            {
                var result = _result is null ? new JsonObject { ["stdout"] = _stdout.ToString(), ["stderr"] = _stderr.ToString(), ["output_truncated"] = _truncated }
                    : (JsonObject)_result.Result.DeepClone();
                result["command_id"] = Id; result["state"] = _state; result["action"] = Action;
                result["workspace_id"] = WorkspaceStore.TaskId(Owner, Turn);
                result["created_at"] = Created.ToString("O"); result["started_at"] = _started?.ToString("O"); result["finished_at"] = _finished?.ToString("O");
                result["elapsed_seconds"] = ((_finished ?? DateTimeOffset.UtcNow) - Created).TotalSeconds;
                if (_error is not null) result["error"] = _error;
                if (!_done.Task.IsCompleted) result["next"] = "Use exec operation=status with command_id; operation=cancel stops only this command and preserves files. Do not reset for ordinary waits or failures.";
                if (summary) { result.Remove("stdout"); result.Remove("stderr"); result.Remove("files"); result.Remove("inputs"); }
                return new(result, summary ? [] : _result?.Files ?? []);
            }
        }
    }
}
