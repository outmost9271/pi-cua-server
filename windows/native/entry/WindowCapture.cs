using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using DeepSeek.Cua.Protocol;
using global::Windows.Graphics.Capture;
using SizeInt32 = global::Windows.Graphics.SizeInt32;
using global::Windows.Graphics.DirectX;
using global::Windows.Graphics.DirectX.Direct3D11;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;
using WinRT;
using PiCua;

namespace DeepSeek.Cua.Windows;

internal sealed class WindowCapture
{
    internal static bool IsSupported => GraphicsCaptureSession.IsSupported();

    internal async Task<object> Capture(AppState app, WindowState window, RequestContext context)
    {
        var geometry = window.Geometry(app, context);
        if (Win32.IsIconic(window.Handle)) throw new NativeFailure("WINDOW_MINIMIZED", "Cannot capture a minimized window");
        EncodedFrame image;
        if (window.Traits.Auxiliary && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            // Older WGC versions can throw inside CreateForWindow for owned HWNDs.
            image = await DialogCapture.Capture(window, geometry, context);
        }
        else
        {
            try { image = await CaptureGraphics(window, geometry, context); }
            catch (OperationFailure error) when ((window.Traits.Auxiliary || window.Traits.Popup) &&
                error.Stage == "screenshot.wgc.item" && error.InnerException?.HResult is unchecked((int)0x80070057) or unchecked((int)0x80004002))
            {
                Console.Error.WriteLine($"{error.Stage}: {error.InnerException.GetType().Name} (0x{error.InnerException.HResult:X8}); PrintWindow");
                image = await DialogCapture.Capture(window, geometry, context);
            }
        }
        context.Check();
        DesktopSession.RequireInteractive();
        var current = window.Geometry(app, context);
        if (current.Pixels.Width != geometry.Pixels.Width || current.Pixels.Height != geometry.Pixels.Height || current.Dpi != geometry.Dpi)
            throw new NativeFailure("WINDOW_CHANGED", $"Window changed during capture: {geometry.Pixels.Width}x{geometry.Pixels.Height} at {geometry.Dpi} DPI -> {current.Pixels.Width}x{current.Pixels.Height} at {current.Dpi} DPI; capture again");
        if (4L * ((image.Bytes.Length + 2) / 3) > context.Config.MaxResponseBytes)
            throw new NativeFailure("NATIVE_RESPONSE_LIMIT", "The screenshot exceeds the configured response byte limit");
        window.Observe(current);
        return new
        {
            mimeType = "image/png", data = Convert.ToBase64String(image.Bytes),
            pixelWidth = image.Width, pixelHeight = image.Height, captureMethod = image.Method,
            windowId = window.Id.ToString(CultureInfo.InvariantCulture),
            bounds = current.Bounds, coordinateSpace = "window-pixels",
        };
    }

    private static async Task<EncodedFrame> CaptureGraphics(WindowState window, WindowGeometry geometry, RequestContext context)
    {
        // On Windows 10 GraphicsCaptureItem.Size can include invisible resize borders, while
        // ContentSize and our pointer origin use DWM's visible frame. The GPU surface is the
        // size of the pool, so fixing only the ContentSize check would leave undefined pixels.
        var expected = new SizeInt32 { Width = geometry.Pixels.Width, Height = geometry.Pixels.Height };
        using var bitmap = await CaptureBitmap(window.Handle, expected, context);
        if (bitmap.PixelWidth != expected.Width || bitmap.PixelHeight != expected.Height)
            throw SizeMismatch("bitmap", expected, bitmap.PixelWidth, bitmap.PixelHeight);

        try { return await Encode(bitmap, context); }
        catch (Exception e) when (e is not (NativeFailure or OperationCanceledException))
        { throw new OperationFailure("screenshot.wgc.encode", e, "CAPTURE_FAILED"); }
    }

    private static async Task<EncodedFrame> Encode(SoftwareBitmap bitmap, RequestContext context)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        context.Check();
        encoder.SetSoftwareBitmap(bitmap);
        // Keep the model image below Pi's resize threshold. Bounds remain in native window pixels.
        var (pixelWidth, pixelHeight) = new CaptureLayout(0, 0, bitmap.PixelWidth, bitmap.PixelHeight).OutputSize();
        if (pixelWidth != bitmap.PixelWidth || pixelHeight != bitmap.PixelHeight)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)pixelWidth;
            encoder.BitmapTransform.ScaledHeight = (uint)pixelHeight;
        }
        await encoder.FlushAsync();
        context.Check();
        if (4 * ((stream.Size + 2) / 3) > (ulong)context.Config.MaxResponseBytes)
            throw new NativeFailure("NATIVE_RESPONSE_LIMIT", "The screenshot exceeds the configured response byte limit");
        var bytes = new byte[checked((int)stream.Size)];
        using (var reader = new DataReader(stream.GetInputStreamAt(0)))
        {
            if (await reader.LoadAsync((uint)bytes.Length) != (uint)bytes.Length)
                throw new NativeFailure("NATIVE_OPERATION", "The encoded screenshot could not be read completely");
            reader.ReadBytes(bytes);
        }

        return new(bytes, pixelWidth, pixelHeight, "wgc");
    }

    private static NativeFailure SizeMismatch(string source, SizeInt32 expected, int width, int height) =>
        new("WINDOW_CHANGED", $"Window bounds {expected.Width}x{expected.Height}, {source} {width}x{height}; capture again");

    // The caller owns the CPU bitmap. The frame wait has its own timeout; request cancellation also covers initialization and encoding.
    private static async Task<SoftwareBitmap> CaptureBitmap(nint hwnd, SizeInt32 expected, RequestContext context)
    {
        context.Check();
        if (!AtStage("availability", () => IsSupported))
            throw new NativeFailure("UNSUPPORTED", "Windows Graphics Capture is not supported on this system");
        using var device = AtStage("device", CreateCaptureDevice);
        var item = AtStage("item", () => CreateItemForWindow(hwnd));
        using var pool = AtStage("pool", () => Direct3D11CaptureFramePool.CreateFreeThreaded(
            device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, expected));
        using var session = AtStage("session", () => pool.CreateCaptureSession(item));
        context.Check();
        AtStage("start", () => { session.IsCursorCaptureEnabled = false; session.StartCapture(); return true; });

        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalMilliseconds < context.Config.ScreenshotTimeoutMs)
        {
            context.Check();
            // WGC requires the window to be rendering
            if (Win32.IsIconic(hwnd))
                throw new NativeFailure("WINDOW_MINIMIZED", "Cannot capture a minimized window");
            using var frame = AtStage("frame", pool.TryGetNextFrame);
            if (frame is not null)
            {
                var contentSize = AtStage("size", () => frame.ContentSize);
                if (contentSize.Width != expected.Width || contentSize.Height != expected.Height)
                    throw SizeMismatch("frame", expected, contentSize.Width, contentSize.Height);

                // Keep the frame alive until GPU readback settles, even when the request is cancelled.
                SoftwareBitmap bitmap;
                try { bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface); }
                catch (Exception e) when (e is not OperationCanceledException)
                { throw new OperationFailure("screenshot.wgc.readback", e, "CAPTURE_FAILED"); }
                if (context.Cancellation.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    context.Check();
                }
                return bitmap;
            }
            await Task.Delay(context.Config.PollIntervalMs, context.Cancellation).ConfigureAwait(false);
        }
        throw new NativeFailure("SCREENSHOT_TIMEOUT", "No capture frame arrived before the deadline; the window may be minimized, closed, or unavailable for capture");
    }

    private static T AtStage<T>(string stage, Func<T> operation)
    {
        try { return operation(); }
        catch (Exception error) when (error is not (NativeFailure or OperationCanceledException))
        { throw new OperationFailure("screenshot.wgc." + stage, error, "CAPTURE_FAILED"); }
    }

    private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        var initHr = RoInitialize(RO_INIT_MULTITHREADED);
        if (initHr < 0 && initHr != RPC_E_CHANGED_MODE)
            Marshal.ThrowExceptionForHR(initHr);

        nint className = 0;
        nint itemPointer = 0;
        IGraphicsCaptureItemInterop? factory = null;
        try
        {
            className = MarshalString.FromManaged("Windows.Graphics.Capture.GraphicsCaptureItem");
            var interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, in interopIid, out factory));
            var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            Marshal.ThrowExceptionForHR(factory.CreateForWindow(hwnd, in itemIid, out itemPointer));
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPointer);
        }
        finally
        {
            if (itemPointer != 0) Marshal.Release(itemPointer);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (className != 0) MarshalString.DisposeAbi(className);
            // S_OK and S_FALSE require a matching call on this thread; RPC_E_CHANGED_MODE does not.
            if (initHr >= 0) RoUninitialize();
        }
    }

    private static IDirect3DDevice CreateCaptureDevice()
    {
        nint d3dDevice = 0;
        nint immediateContext = 0;
        nint dxgiDevice = 0;
        nint winrtDevice = 0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(
                0, D3D_DRIVER_TYPE_HARDWARE, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                0, 0, D3D11_SDK_VERSION, out d3dDevice, out _, out immediateContext));
            var dxgiDeviceIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3dDevice, in dxgiDeviceIid, out dxgiDevice));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out winrtDevice));
            return MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevice);
        }
        finally
        {
            // The projection owns its references; release only the raw references returned by the native APIs.
            if (winrtDevice != 0) Marshal.Release(winrtDevice);
            if (dxgiDevice != 0) Marshal.Release(dxgiDevice);
            if (immediateContext != 0) Marshal.Release(immediateContext);
            if (d3dDevice != 0) Marshal.Release(d3dDevice);
        }
    }

    private const uint RO_INIT_MULTITHREADED = 1;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, in Guid iid, out nint result);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IGraphicsCaptureItemInterop factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint pAdapter, uint driverType, nint software, uint flags,
        nint pFeatureLevels, uint featureLevels, uint sdkVersion,
        out nint ppDevice, out uint pFeatureLevel, out nint ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
