using System.Text.RegularExpressions;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private readonly SemaphoreSlim _imageGate = new(1);
    private DateTimeOffset _nextImageCheck;
    internal string? ImageUpdateError { get; private set; }

    internal async Task CheckImageUpdateAsync(CancellationToken ct, bool force = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        ct = stop.Token;
        await _imageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!force && _time.GetUtcNow() < _nextImageCheck) return;
            // Failed checks also wait until the next scheduled attempt or plugin reload.
            _nextImageCheck = _time.GetUtcNow().AddDays(1);
            await TryUseLocalImageAsync(ct).ConfigureAwait(false);
            var image = _config().SandboxImage;
            var tracksLatest = !image.Contains('@') &&
                (image.LastIndexOf(':') <= image.LastIndexOf('/') || image.EndsWith(":latest", StringComparison.Ordinal));
            if (tracksLatest || Volatile.Read(ref _executionImage) is null)
            {
                await DockerAsync(["pull", image], 300, ct).ConfigureAwait(false);
                var updated = await InspectExecutionImageAsync(ct).ConfigureAwait(false);
                // Publish only verified content. Running commands retain their own image ID.
                Volatile.Write(ref _executionImage, updated);
                _imageReady = true;
            }
            ImageUpdateError = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            ImageUpdateError = ex.Message;
            if (Volatile.Read(ref _executionImage) is null) throw;
        }
        finally { _imageGate.Release(); }
    }

    private async Task<string> ExecutionImageAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _executionImage) is { } cached) return cached;
        // A slow background pull must not block commands when a compatible local image exists.
        if (await TryUseLocalImageAsync(ct).ConfigureAwait(false) is { } local) return local;
        await CheckImageUpdateAsync(ct).ConfigureAwait(false);
        return Volatile.Read(ref _executionImage) ?? throw new IOException(
            "沙盒镜像不可用，请检查 Docker 和网络后重载插件。" + ImageUpdateError);
    }

    private async Task<string?> TryUseLocalImageAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _executionImage) is { } cached) return cached;
        try
        {
            var local = await InspectExecutionImageAsync(ct).ConfigureAwait(false);
            var previous = Interlocked.CompareExchange(ref _executionImage, local, null);
            _imageReady = true;
            return previous ?? local;
        }
        catch (IOException) { return Volatile.Read(ref _executionImage); }
    }

    private async Task<string> InspectExecutionImageAsync(CancellationToken ct)
    {
        var inspected = await DockerAsync(["image", "inspect", "--format",
            "{{.Id}} {{ index .Config.Labels \"io.shiroka.playground.protocol\" }}", _config().SandboxImage], 15, ct).ConfigureAwait(false);
        var fields = inspected.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[1] != "2") throw new IOException("镜像不支持 Playground 运行协议 2，请使用兼容的 Playground 专用镜像。");
        if (!Regex.IsMatch(fields[0], "^sha256:[a-f0-9]{64}$")) throw new IOException("Docker 未返回有效的镜像内容 ID。");
        return fields[0];
    }
}
