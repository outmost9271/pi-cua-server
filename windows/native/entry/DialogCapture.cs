using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using DeepSeek.Cua.Protocol;
using PiCua;

namespace DeepSeek.Cua.Windows;

// WGC can reject owned dialogs, transient tool windows and menus on Windows 10. Ask the
// specific window to render into a private bitmap. Never read a screen or monitor DC.
internal static class DialogCapture
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);

    // PrintWindow is synchronous and may block in the recipient. A timed-out worker keeps
    // ownership of its own DC and slot until it returns; do not accumulate blocked threads.
    private static readonly SemaphoreSlim Slot = new(1, 1);

    internal static async Task<EncodedFrame> Capture(WindowState window, WindowGeometry geometry, RequestContext context)
    {
        context.Check();
        if (!Slot.Wait(0)) throw new NativeFailure("CAPTURE_BUSY", "上次窗口绘制尚未结束");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
        deadline.CancelAfter(Math.Min(context.Config.ScreenshotTimeoutMs, 2500));
        var token = deadline.Token;
        var task = Task.Run(() => {
            try { return Render(window, geometry, token); }
            finally { Slot.Release(); }
        });
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            context.Check();
            throw new NativeFailure("SCREENSHOT_TIMEOUT", "PrintWindow 绘制超时，可尝试读取控件树");
        }
    }

    private static EncodedFrame Render(WindowState window, WindowGeometry geometry, CancellationToken token)
    {
        var stage = "screenshot.print.validate";
        try
        {
            token.ThrowIfCancellationRequested();
            DesktopSession.RequireInteractive();
            var hwnd = window.Handle;
            if (!window.IsCurrent || !WindowState.IsOnScreen(hwnd) || !Win32.GetWindowRect(hwnd, out var rect))
                throw new NativeFailure("WINDOW_CHANGED", "目标弹窗已关闭、隐藏或最小化");
            if (IsHungAppWindow(hwnd)) throw new NativeFailure("CAPTURE_BUSY", "目标窗口未响应");
            if (GetWindowDisplayAffinity(hwnd, out var affinity) ? affinity != 0 : Marshal.GetLastWin32Error() == 5)
                throw new NativeFailure("PERMISSION_DENIED", "目标窗口不允许捕获");
            var visible = new CaptureLayout(geometry.Pixels.Left, geometry.Pixels.Top, geometry.Pixels.Width, geometry.Pixels.Height);
            var (x, y) = visible.OffsetIn(new(rect.Left, rect.Top, rect.Width, rect.Height));
            var (width, height) = visible.OutputSize();
            stage = "screenshot.print.paint";
            using var surface = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppRgb);
            using (var painter = Graphics.FromImage(surface))
            {
                painter.Clear(Color.Black);
                var dc = painter.GetHdc();
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!window.IsCurrent) throw new NativeFailure("WINDOW_CHANGED", "弹窗已失效");
                    if (!PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { painter.ReleaseHdc(dc); }
            }
            token.ThrowIfCancellationRequested();
            if (!Win32.GetWindowRect(hwnd, out var after) || after.Width != rect.Width || after.Height != rect.Height)
                throw new NativeFailure("WINDOW_CHANGED", "绘制期间窗口外框发生变化");
            stage = "screenshot.print.encode";
            using var image = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(image))
            {
                g.InterpolationMode = width == visible.Width && height == visible.Height
                    ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(surface, new Rectangle(0, 0, width, height), new Rectangle(x, y, visible.Width, visible.Height), GraphicsUnit.Pixel);
            }
            if (Blank(image)) throw new NativeFailure("CAPTURE_EMPTY", "弹窗没有返回有效图像，请使用控件树");
            using var bytes = new MemoryStream();
            image.Save(bytes, ImageFormat.Png);
            return new(bytes.ToArray(), width, height, "printWindow");
        }
        catch (Exception e) when (e is not (OperationCanceledException or NativeFailure))
        { throw new OperationFailure(stage, e, "CAPTURE_FAILED"); }
    }

    // Some composited surfaces report success but paint nothing. Reject a uniform buffer.
    private static unsafe bool Blank(Bitmap image)
    {
        var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var first = (byte*)data.Scan0;
            for (int y = 0; y < data.Height; y++)
            {
                var row = first + y * data.Stride;
                for (int x = 0; x < data.Width * 3; x += 3)
                    if (row[x] != first[0] || row[x + 1] != first[1] || row[x + 2] != first[2]) return false;
            }
            return true;
        }
        finally { image.UnlockBits(data); }
    }
}
