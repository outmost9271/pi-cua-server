using System.Text.Json;
using DeepSeek.Cua.Protocol;

namespace PiCua;

public interface IDesktopSession : IAsyncDisposable
{
    Task<object> Execute(NativeRequest request, CancellationToken cancellation);
}

// Never put exception messages, stack traces, clipboard data or the request into diagnostics.
public sealed class OperationFailure(string stage, Exception cause, string code = "NATIVE_OPERATION")
    : Exception(stage, cause)
{
    public string Stage { get; } = stage;
    public string Code { get; } = code;
}

internal sealed record Rpc(string Id, string Method, JsonElement Params)
{
    private static readonly string[] Methods = [
        "getCapabilities", "listApps", "findApps", "getApp", "launchApp", "activate", "show", "listWindows",
        "getState", "listActions", "getActionSchema", "performAction", "invoke", "toggleMouse", "mouseMove",
        "click", "setValue", "selectText", "typeText", "paste", "pressKey", "sendKeyEvent", "scroll", "drag", "screenshot"
    ];

    public static Rpc Decode(string text)
    {
        var root = WireJson.Parse(text);
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
            !root.TryGetProperty("jsonrpc", out var v) || v.ValueKind != JsonValueKind.String || v.GetString() != "2.0" ||
            !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString()!.Length is 0 or > 128 ||
            !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("params", out var args) || args.ValueKind != JsonValueKind.Object)
            throw new NativeFailure("INVALID_REQUEST", "需要包含字符串 id、method 和对象 params 的 JSON-RPC 2.0 请求");
        return new(id.GetString()!, method.GetString()!, args);
    }

    // Enforce the public method set; private native operations and host limits never travel over the wire.
    private NativeRequest ToNative()
    {
        if (!Methods.Contains(Method)) throw new NativeFailure("METHOD_NOT_FOUND", "未知操作");
        var p = Params.EnumerateObject().ToDictionary(x => x.Name, x => (object)x.Value, StringComparer.Ordinal);
        if (Method == "findApps") p["maxAppMatches"] = 50;
        if (Method == "getState") { p.TryAdd("maxDepth", 25); p.TryAdd("maxElements", 2000); }
        if (Method == "paste")
        {
            p["maxElements"] = 2000; p["maxDepth"] = 25;
            p["maxClipboardBytes"] = 1024 * 1024; p["pasteReadTimeoutMs"] = 5000;
        }
        if (Method == "drag") { p["durationMs"] = 350; p["steps"] = 22; }
        if (Method == "click" && Params.TryGetProperty("holdMs", out var hold) &&
            (hold.ValueKind != JsonValueKind.Number || !hold.TryGetInt32(out var ms) || ms is < 0 or > 5000))
            throw new NativeFailure("INVALID_ARGUMENT", "holdMs 必须在 0 到 5000 之间");
        if (Method == "toggleMouse" && Params.TryGetProperty("direction", out var direction) && direction.ValueKind == JsonValueKind.String && direction.ValueEquals("up"))
            p.Remove("useSystemInput");
        return NativeRequest.Parse(JsonSerializer.SerializeToElement(new { id = Id, method = Method, @params = p }, WireJson.Options));
    }

    public static object Error(string? id, int code, string reason, string message) =>
        new { jsonrpc = "2.0", id, error = new { code, message, data = new { code = reason } } };
    public static object Success(string id, object result) => new { jsonrpc = "2.0", id, result };

    public static async Task<object> Dispatch(string text, IDesktopSession session, CancellationToken token)
    {
        string? id = null;
        string stage = "rpc.decode";
        try
        {
            var call = Decode(text);
            id = call.Id;
            stage = "rpc.validate";
            var request = call.ToNative();
            stage = request.Method;
            var result = await session.Execute(request, token);
            return Success(id, result);
        }
        catch (JsonException) when (id == null) { return Error(id, -32700, "PARSE_ERROR", "无法解析 JSON"); }
        catch (NativeFailure e)
        {
            return Error(id, e.Code switch {
                "METHOD_NOT_FOUND" => -32601, "INVALID_REQUEST" => -32600,
                "INVALID_ARGUMENT" => -32602, _ => -32000
            }, e.Code, e.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            var failure = e as OperationFailure;
            var cause = failure?.InnerException ?? e;
            stage = failure?.Stage ?? stage;
            var code = failure?.Code ?? "NATIVE_OPERATION";
            var exception = cause.GetType().Name;
            var hresult = $"0x{cause.HResult:X8}";
            var message = $"{stage}: {exception} ({hresult})，请先重新观察再决定后续操作";
            Console.Error.WriteLine($"{code}: {message}");
            return new { jsonrpc = "2.0", id, error = new { code = -32000, message, data = new { code, stage, exception, hresult } } };
        }
    }
}
