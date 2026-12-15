using System.Windows.Automation;
using DeepSeek.Cua.Protocol;
using PiCua;

namespace DeepSeek.Cua.Windows;

// Upstream desktop diagnostics only; this process never opens the old private pipe service.
internal static class NativeServer
{
    internal static void Report(string code, Exception e) => Console.Error.WriteLine($"{code}: {e.GetType().Name}");
}

internal sealed class WindowsSession : IDesktopSession
{
    private static readonly NativeConfig Limits = new(CuaHost.MaxRequest, CuaHost.MaxResponse,
        AxTimeoutMs: 15000, TextEventIntervalMs: 0, ScreenshotTimeoutMs: 15000, TimeoutMs: 60000,
        GraceMs: 5000, PollIntervalMs: 25, MaxClickHoldMs: 5000, MaxDiffNotifications: 50,
        InputGap: new(null, new(1000, 4000, InputEvents.Keyboard), new(500, 1000, InputEvents.All)),
        RecentActivityWindowMs: 0);
    private readonly DesktopExecutor executor;
    private readonly ClientState state = new();

    public WindowsSession(DesktopExecutor executor)
    {
        this.executor = executor;
        executor.Connect(state, Limits);
    }

    public async Task<object> Execute(NativeRequest request, CancellationToken cancellation)
    {
        // Always allow releasing earlier input, even if the interactive desktop has since locked.
        var releasing = request.Method is "sendKeyEvent" or "toggleMouse" && request.Params.GetProperty("direction").ValueEquals("up");
        if (!releasing && request.Method != "getCapabilities") DesktopSession.RequireInteractive();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        NativeFailure? failure = null;
        try
        {
            // Don't let a timed-out COM call race the next action or disposal of its state.
            var result = await executor.Execute(request, state, Limits, stop.Token, error => {
                Interlocked.CompareExchange(ref failure, error, null);
                try { stop.Cancel(); } catch (ObjectDisposedException) { }
            });
            if (failure != null) throw failure;
            return result;
        }
        catch (OperationCanceledException) when (failure != null) { throw failure; }
        catch (ElementNotAvailableException) { throw new NativeFailure("STALE_SNAPSHOT", "请重新读取辅助功能树"); }
        catch (ElementNotEnabledException) { throw new NativeFailure("ELEMENT_DISABLED", "控件不可用"); }
        catch (UnauthorizedAccessException error) { throw new OperationFailure(request.Method, error, "PERMISSION_DENIED"); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await executor.ReleaseConnection(state, Limits.GraceMs); }
        finally { state.Clear(); }
    }
}
