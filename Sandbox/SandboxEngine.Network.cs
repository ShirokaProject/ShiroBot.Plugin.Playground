using System.Security.Cryptography;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private string RuntimeScript(string resource, string prefix)
    {
        using var source = typeof(SandboxEngine).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException("缺少内置运行程序，请重新安装 Playground。");
        using var content = new MemoryStream();
        source.CopyTo(content);
        var bytes = content.ToArray();
        var filename = prefix + "-" + Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant() + ".py";
        WorkspaceStore.RejectLinks(_data);
        Directory.CreateDirectory(_data);
        var path = Path.Combine(_data, filename);
        WorkspaceStore.RejectLinks(path);
        if (!File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        else if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) throw new IOException("内置运行程序校验失败，请重新安装 Playground。");
        return path;
    }

    private static string[] EgressArguments(string network)
    {
        const string proxy = "http://playground-egress:3128";
        return ["--network", network, "--env", "HTTP_PROXY=" + proxy, "--env", "HTTPS_PROXY=" + proxy,
            "--env", "http_proxy=" + proxy, "--env", "https_proxy=" + proxy, "--env", "ALL_PROXY=" + proxy,
            "--env", "all_proxy=" + proxy, "--env", "NO_PROXY=", "--env", "no_proxy=",
            "--env", "npm_config_proxy=" + proxy, "--env", "npm_config_https_proxy=" + proxy];
    }

    private async Task<EgressLease> OpenEgressAsync(string name, CancellationToken ct, string? taskId = null)
    {
        var lease = new EgressLease(this, name + "-net", name + "-egress");
        try
        {
            string[] taskLabel = taskId is null ? [] : ["--label", "uk.greepar.playground.task=" + taskId];
            // Isolated gateway mode leaves no bridge address on which host services can listen.
            // Unsupported engines fail closed rather than falling back to an ordinary bridge.
            await DockerAsync(["network", "create", "--internal", "--driver", "bridge", "--opt",
                "com.docker.network.bridge.gateway_mode_ipv4=isolated", "--label", "uk.greepar.playground.owner=" + _owner,
                .. taskLabel, lease.Network], 20, ct).ConfigureAwait(false);
            await DockerAsync(["create", "--name", lease.Proxy, "--label", "uk.greepar.playground.owner=" + _owner,
                .. taskLabel, "--network", "bridge", "--cpus", "0.25", "--memory", "192m", "--memory-swap", "192m", "--pids-limit", "64",
                "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--init", "--user", "65534:65534",
                "--sysctl", "net.ipv4.ip_forward=0",
                "--mount", DockerHost.BindMount(RuntimeScript("Playground.EgressProxy.py", "egress"), "/sandbox_proxy.py", readOnly: true),
                "--env", "PLAYGROUND_UPSTREAM_PROXY=" + _config().UpstreamProxy.Trim(),
                "--log-driver", "none", "--entrypoint", "/usr/local/bin/python", RuntimeImage,
                "/sandbox_proxy.py", "playground-egress"], 20, ct).ConfigureAwait(false);
            await DockerAsync(["network", "connect", "--alias", "playground-egress", lease.Network, lease.Proxy], 20, ct).ConfigureAwait(false);
            await DockerAsync(["start", lease.Proxy], 20, ct).ConfigureAwait(false);
            await DockerAsync(["exec", lease.Proxy, "python", "-c", """
                import socket, time
                for attempt in range(50):
                    try:
                        socket.create_connection(('playground-egress',3128), timeout=1).close()
                        break
                    except OSError:
                        if attempt == 49: raise
                        time.sleep(0.1)
                """], 15, ct).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class EgressLease(SandboxEngine engine, string network, string proxy) : IAsyncDisposable
    {
        public string Network => network;
        public string Proxy => proxy;
        public async ValueTask DisposeAsync()
        {
            var removed = await engine.DockerAsync(["rm", "-f", proxy], 20, CancellationToken.None, check: false).ConfigureAwait(false);
            if (removed.ExitCode != 0 && !string.IsNullOrWhiteSpace((await engine.DockerAsync(["ps", "-aq", "--filter", "name=^/" + proxy + "$"], 10, CancellationToken.None).ConfigureAwait(false)).Output))
                throw new IOException("无法停止联网网关，请检查 Docker 后重试。");
            var detached = await engine.DockerAsync(["network", "rm", network], 20, CancellationToken.None, check: false).ConfigureAwait(false);
            if (detached.ExitCode != 0 && !string.IsNullOrWhiteSpace((await engine.DockerAsync(["network", "ls", "-q", "--filter", "name=^" + network + "$"], 10, CancellationToken.None).ConfigureAwait(false)).Output))
                throw new IOException("无法清理任务网络，请检查 Docker 后重试。");
        }
    }
}
