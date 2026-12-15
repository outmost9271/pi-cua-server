using DeepSeek.Cua.Protocol;

namespace DeepSeek.Cua.Windows;

// All measurements are physical pixels. PrintWindow includes the resize border, WGC does not.
internal readonly record struct CaptureLayout(int Left, int Top, int Width, int Height)
{
    internal (int Width, int Height) OutputSize()
    {
        if (Width <= 0 || Height <= 0) throw new NativeFailure("WINDOW_CHANGED", "窗口无有效大小");
        var scale = Math.Min(1d, 1600d / Math.Max(Width, Height));
        return (Math.Max(1, (int)Math.Round(Width * scale)), Math.Max(1, (int)Math.Round(Height * scale)));
    }

    internal (int X, int Y) OffsetIn(CaptureLayout outer)
    {
        long x = (long)Left - outer.Left, y = (long)Top - outer.Top;
        if (Width <= 0 || Height <= 0 || x < 0 || y < 0 || x + Width > outer.Width || y + Height > outer.Height)
            throw new NativeFailure("WINDOW_CHANGED", $"可见尺寸 {Width}×{Height} 不在外框 {outer.Width}×{outer.Height} 内，请重新观察");
        if (outer.Width > 16384 || outer.Height > 16384 || (long)outer.Width * outer.Height > 32 * 1024 * 1024)
            throw new NativeFailure("CAPTURE_LIMIT", "窗口超出截图资源上限");
        return ((int)x, (int)y);
    }
}

internal sealed record EncodedFrame(byte[] Bytes, int Width, int Height, string Method);
