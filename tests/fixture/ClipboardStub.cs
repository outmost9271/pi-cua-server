// Linux tests link the production ClipboardPaste and supply only its Win32/STA boundary.
// Use real unmanaged copies so double-free, premature transfer and disposal are observable.
using System.Runtime.InteropServices;
using System.Text;
using DeepSeek.Cua.Protocol;

namespace System.Windows.Forms { internal enum Keys { V, ControlKey } }

namespace DeepSeek.Cua.Windows
{
    internal sealed class WindowState { internal bool IsCurrent => true; }
    internal static class DesktopSession { internal static void RequireInteractive() { } }
    internal sealed class RequestContext
    {
        internal readonly CancellationTokenSource Stop = new();
        internal CancellationToken Cancellation => Stop.Token;
        internal void Check() => Cancellation.ThrowIfCancellationRequested();
        internal RequestContext Sta => this;
        internal nint Handle => 1;
        internal Task<T> Invoke<T>(Func<RequestContext,T> fn, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = fn(this);
            token.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }
    internal static class Input
    {
        internal static Action? OnPaste;
        internal static void PressWindowVk(WindowState w, System.Windows.Forms.Keys key, bool extended,
            System.Windows.Forms.Keys[] mods, RequestContext context) => OnPaste!();
    }
    internal static class Win32
    {
        private static readonly Dictionary<nint, nuint> Allocations = [];
        private static readonly Dictionary<uint, nint> Data = [];
        private static nint owner, opened;
        private static uint sequence;
        internal static bool FailNextPublish;
        internal static int Busy;
        internal static int Count => Data.Count;
        internal static nint GlobalAlloc(uint flags, nuint size)
        {
            var h = Marshal.AllocHGlobal((int)size);
            Allocations.Add(h, size); return h;
        }
        internal static nint GlobalFree(nint h)
        {
            if (!Allocations.Remove(h)) throw new InvalidOperationException("double free");
            Marshal.FreeHGlobal(h); return 0;
        }
        internal static nint GlobalLock(nint h) => Allocations.ContainsKey(h) ? h : 0;
        internal static void GlobalUnlock(nint h) { }
        internal static nuint GlobalSize(nint h) => Allocations[h];
        internal static uint RegisterClipboardFormat(string name) => 0xc001;
        internal static nint GetClipboardOwner() => owner;
        internal static uint GetClipboardSequenceNumber() => sequence;
        internal static bool OpenClipboard(nint handle)
        {
            if (opened != 0) throw new InvalidOperationException("recursive clipboard open");
            if (Busy > 0) { Busy--; return false; }
            opened = handle; return true;
        }
        internal static void CloseClipboard() { opened = 0; }
        internal static uint EnumClipboardFormats(uint previous)
        {
            Marshal.SetLastPInvokeError(0);
            return previous == 0 ? Data.Keys.FirstOrDefault() : Data.Keys.SkipWhile(k => k != previous).Skip(1).FirstOrDefault();
        }
        internal static nint GetClipboardData(uint id) => Data[id];
        internal static nint SetClipboardData(uint format, nint memory)
        {
            if (FailNextPublish) { FailNextPublish = false; return 0; }
            if (opened == 0) throw new InvalidOperationException("not open");
            Data.Add(format, memory); sequence++; return memory;
        }
        internal static bool EmptyClipboard()
        {
            if (opened == 0) throw new InvalidOperationException("not open");
            foreach (var memory in Data.Values) GlobalFree(memory);
            Data.Clear(); owner = opened; sequence++; return true;
        }
        internal static void Replace(params (uint Format, string Text)[] values)
        {
            if (!OpenClipboard(2)) throw new InvalidOperationException("busy");
            EmptyClipboard();
            foreach (var (id, text) in values)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var ptr = GlobalAlloc(0, (nuint)bytes.Length);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                SetClipboardData(id, ptr);
            }
            CloseClipboard();
        }
        internal static byte[] Read(uint id)
        {
            var ptr = Data[id]; var bytes = new byte[(int)GlobalSize(ptr)];
            Marshal.Copy(ptr, bytes, 0, bytes.Length); return bytes;
        }
        internal static void VerifyClean()
        {
            Replace();
            if (Allocations.Count != 0) throw new InvalidOperationException("clipboard allocation leak");
        }
    }
}
