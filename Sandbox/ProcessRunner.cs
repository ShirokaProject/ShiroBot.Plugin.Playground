using System.Diagnostics;
using System.Text;

namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record ProcessResult(int ExitCode, string Output, string Error);
internal interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct);
}
internal interface IStreamingProcessRunner : IProcessRunner
{
    Task<ProcessResult> RunStreamingAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct, Action<string> line);
}

internal sealed class ProcessRunner : IStreamingProcessRunner
{
    public Task<ProcessResult> RunAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct) =>
        RunCoreAsync(command, arguments, input, timeoutSeconds, ct, null);
    public Task<ProcessResult> RunStreamingAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct, Action<string> line) =>
        RunCoreAsync(command, arguments, input, timeoutSeconds, ct, line);
    private static async Task<ProcessResult> RunCoreAsync(string command, IReadOnlyList<string> arguments, string? input, int timeoutSeconds, CancellationToken ct, Action<string>? line)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(command) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = encoding, StandardOutputEncoding = encoding, StandardErrorEncoding = encoding, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        process.Start();
        var stdout = ReadBoundedAsync(process.StandardOutput, timeout.Token, line);
        var stderr = ReadBoundedAsync(process.StandardError, timeout.Token);
        try
        {
            if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch (InvalidOperationException) { }
            try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); } catch (OperationCanceledException) { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct, Action<string>? line = null)
    {
        const int maximum = 262144;
        var result = new StringBuilder();
        var buffer = new char[4096];
        var pending = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (line is null)
            {
                if (result.Length < maximum) result.Append(buffer, 0, Math.Min(read, maximum - result.Length));
                continue;
            }
            result.Append(buffer, 0, read);
            if (result.Length > maximum) result.Remove(0, result.Length - maximum);
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] == '\n') { line(pending.ToString()); pending.Clear(); }
                else if (pending.Length < maximum) pending.Append(buffer[index]);
            }
        }
        if (line is not null && pending.Length > 0) line(pending.ToString());
        return result.ToString();
    }
}
