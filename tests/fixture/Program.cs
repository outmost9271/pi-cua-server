using DeepSeek.Cua.Protocol;
using PiCua;

// No desktop or shell: only replace the final native dispatch in the real TLS/RPC server.
try
{
    if (args is ["--policies"]) { await PolicyTests.Run(); return 0; }
    var config = ServerConfig.Load();
    if (config.Listen != "127.0.0.1") throw new InvalidOperationException("fixture requires loopback");
    await CuaHost.Run(config, () => new TestDesktop());
    return 0;
}
catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }

sealed class TestDesktop : IDesktopSession
{
    private readonly string handle = Guid.NewGuid().ToString("N");
    private bool visible = true;
    private bool restore = true;
    private readonly object[] windows = [
        new { windowId = "42", title = "测试窗口", bounds = new { x = 0, y = 0, width = 2, height = 2 } },
        new { windowId = "43", title = "", ownerWindowId = "42", className = "TestPopup", isToolWindow = true, isAuxiliary = true,
            isOnScreen = true, bounds = new { x = 1, y = 0, width = 2, height = 2 } },
    ];
    public async Task<object> Execute(NativeRequest r, CancellationToken token)
    {
        Console.WriteLine("CALL " + r.Method);
        var p = r.Params;
        if (p.TryGetProperty("appHandle", out var h) && h.GetString() != handle) throw new NativeFailure("STALE_APP", "重新选择应用");
        switch (r.Method)
        {
            case "getCapabilities": return new { sessionLocked = false, features = new { clipboardRestore = restore }, permissions = new { accessibility = true, screenRecording = true } };
            case "listApps": return new[] { new { id = "test", name = "测试", isRunning = true } };
            case "findApps":
                if (p.GetProperty("query").GetString() == "slow") await Task.Delay(30000, token);
                return new[] { new { id = "test", displayName = "测试", isRunning = true } };
            case "getApp":
                var selector = p.GetProperty("selector").GetString();
                visible = selector != "stopped";
                restore = selector != "legacy";
                return new { appHandle = handle, running = selector == "test", name = "测试" };
            case "launchApp": visible = true; return new { appHandle = handle, running = true, dispatched = true };
            case "listWindows": return visible ? windows : Array.Empty<object>();
            case "screenshot" when p.GetProperty("windowId").ValueEquals("43"):
                throw new OperationFailure("screenshot.print.paint", new ArgumentException("must-not-leak"), "CAPTURE_FAILED");
            case "screenshot" when p.GetProperty("windowId").ValueEquals("44"):
                throw new NativeFailure("WINDOW_CHANGED", "窗口已经改变");
            case "screenshot": return new { windowId = "42", captureMethod = "wgc", pixelWidth = 1, pixelHeight = 1, bounds = new { width = 2, height = 2 },
                mimeType = "image/png", data = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=" };
            case "getState": return new { windowId = p.GetProperty("windowId").GetString(), windows, tree = "[1] 按钮", snapshotId = "snap-1", truncated = false };
            case "click" when p.TryGetProperty("holdMs", out var duration): await Task.Delay(duration.GetInt32(), token); break;
        }
        return new { dispatched = true, method = r.Method, args = p };
    }
    public ValueTask DisposeAsync() { Console.WriteLine("RELEASE"); return ValueTask.CompletedTask; }
}
