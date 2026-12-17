namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed partial class SandboxEngine
{
    private static string[] EgressArguments(string network)
    {
        const string proxy = "http://playground-egress:3128";
        return ["--network", network, "--env", "HTTP_PROXY=" + proxy, "--env", "HTTPS_PROXY=" + proxy,
            "--env", "http_proxy=" + proxy, "--env", "https_proxy=" + proxy, "--env", "ALL_PROXY=" + proxy,
            "--env", "all_proxy=" + proxy, "--env", "NO_PROXY=", "--env", "no_proxy=",
            "--env", "npm_config_proxy=" + proxy, "--env", "npm_config_https_proxy=" + proxy];
    }

    private async Task<EgressLease> OpenEgressAsync(string name, CancellationToken ct)
    {
        var lease = new EgressLease(this, name + "-net", name + "-egress");
        try
        {
            // Isolated gateway mode leaves no bridge address on which host services can listen.
            // Unsupported engines fail closed rather than falling back to an ordinary bridge.
            await DockerAsync(["network", "create", "--internal", "--driver", "bridge", "--opt",
                "com.docker.network.bridge.gateway_mode_ipv4=isolated", "--label", "uk.greepar.playground.owner=" + _owner,
                lease.Network], 20, ct).ConfigureAwait(false);
            // Give Python a short startup budget; once listening, apply the steady 0.1 CPU cap.
            // A 0.1 cap from the first instruction starves interpreter startup and delays every call by ~10s.
            await DockerAsync(["create", "--name", lease.Proxy, "--label", "uk.greepar.playground.owner=" + _owner,
                "--network", "bridge", "--cpus", "0.5", "--memory", "64m", "--memory-swap", "64m", "--pids-limit", "32",
                "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--init", "--user", "65534:65534",
                "--sysctl", "net.ipv4.ip_forward=0",
                "--log-driver", "none", "--entrypoint", "/usr/local/bin/python", _config().SandboxImage,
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
            await DockerAsync(["update", "--cpus", "0.1", lease.Proxy], 20, ct).ConfigureAwait(false);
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
            await engine.DockerAsync(["rm", "-f", proxy], 20, CancellationToken.None, check: false).ConfigureAwait(false);
            await engine.DockerAsync(["network", "rm", network], 20, CancellationToken.None, check: false).ConfigureAwait(false);
        }
    }
}
