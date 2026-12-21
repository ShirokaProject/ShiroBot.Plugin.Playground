using System.Reflection;
using System.Text.Json.Nodes;
using ShiroBot.Plugin.Playground;
using ShiroBot.Plugin.Playground.Services;
using ShiroBot.SDK.Plugin;

internal static class ServiceContractChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    internal static async Task RunAsync()
    {
        Check(!typeof(Plugin).Assembly.GetReferencedAssemblies().Any(name => name.Name!.Contains("AiChat", StringComparison.OrdinalIgnoreCase)), "Playground still depends on AIChat.");
        var registrations = new Dictionary<string, (PluginUtf8Handler Handler, byte[] Metadata)>();
        var services = DispatchProxy.Create<IPluginServices, ServiceProxy>();
        ((ServiceProxy)(object)services).Call = (method, args) => {
            if (method.Name != "ProvideUtf8") throw new NotSupportedException(method.Name);
            registrations.Add((string)args![0]!, ((PluginUtf8Handler)args[1]!, ((ReadOnlyMemory<byte>)args[2]!).ToArray()));
            return new Subscription();
        };
        var lifetime = DispatchProxy.Create<IPluginLifetime, ServiceProxy>();
        ((ServiceProxy)(object)lifetime).Call = (method, args) => method.Name == "Track" ? args![0] :
            method.Name == "get_Stopping" ? CancellationToken.None : throw new NotSupportedException(method.Name);
        var admin = false;
        var bot = DispatchProxy.Create<IBotContext, ServiceProxy>();
        ((ServiceProxy)(object)bot).Call = (method, _) => method.Name switch {
            "get_Services" => services, "get_Lifetime" => lifetime, "IsAdmin" => admin, _ => throw new NotSupportedException(method.Name) };
        var plugin = new Plugin();
        typeof(PluginBase).GetProperty("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(plugin, bot);
        typeof(Plugin).GetMethod("RegisterServices", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(plugin, null);
        Check(registrations.Keys.Order().SequenceEqual(new[] { "playground.exec", "playground.install", "playground.reset", "playground.run", "playground.status" }), "Unexpected service exports.");
        foreach (var (_, metadata) in registrations.Values)
        {
            var info = JsonNode.Parse(metadata)!;
            Check(info["protocol"]!.GetValue<string>() == "context-v1" && info["parameters"]!["type"]!.GetValue<string>() == "object", "Missing neutral service metadata.");
        }
        var exec = JsonNode.Parse(registrations["playground.exec"].Metadata)!;
        var properties = exec["parameters"]!["properties"]!;
        Check(properties["operation"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(new[] { "start", "status", "cancel", "list" }) &&
            properties["wait_ms"]!["maximum"]!.GetValue<int>() == 10000 && properties["command_id"]!["type"]!.GetValue<string>() == "string" &&
            JsonNode.Parse(registrations["playground.reset"].Metadata)!["description"]!.GetValue<string>().StartsWith("LAST RESORT"), "Command control schema or reset-last-resort guidance missing.");
        Console.WriteLine("PASS: CommandServiceContract (existing exec/status exports gain start/status/cancel/list IDs and bounded wait; reset explicitly last resort)");
        var request = """{"arguments":{"command":"echo ok"},"context":{"platform":"qq","instance_id":"test","channel_type":"Group","channel_id":"g","sender_id":"alice","is_group":true,"proactive":false}}""";
        async Task<string> Call(string json) => JsonNode.Parse((await registrations["playground.exec"].Handler(System.Text.Encoding.UTF8.GetBytes(json), default)).Span)!["content"]!.GetValue<string>();
        Check((await Call(request)).Contains("不允许"), "Default configuration allowed non-admin execution.");
        admin = true;
        Check((await Call(request)).Contains("context.task_id"), "Missing task identity reached execution.");
        var denied = JsonNode.Parse(request)!; denied["context"]!["proactive"] = true;
        Check((await Call(denied.ToJsonString())).Contains("不允许"), "Proactive call bypassed provider authorization.");
        var reply = PluginJson.ToNode(new SandboxReply("ok", [new("/snapshot/tone.wav", "tone.wav", "audio/wav")]))!;
        Check(reply["content"]!.GetValue<string>() == "ok" && reply["files"]![0]!["local_path"]!.GetValue<string>() == "/snapshot/tone.wav" &&
            reply["files"]![0]!["file_name"]!.GetValue<string>() == "tone.wav" && reply["files"]![0]!["mime"]!.GetValue<string>() == "audio/wav", "Neutral attachment wire format changed.");
        Console.WriteLine("PASS: NeutralServiceContract (SDK-only assembly, five service exports, context-v1 metadata, admin-only default, trusted task requirement, proactive denial, file wire format)");
    }

    private sealed class Subscription : IDisposable { public void Dispose() { } }
}

public class ServiceProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Call { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!, args);
}
