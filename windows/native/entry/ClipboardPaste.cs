using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeepSeek.Cua.Protocol;
using Forms = System.Windows.Forms;

namespace DeepSeek.Cua.Windows;

// Snapshot raw clipboard formats on the owning STA. Never deserialize clipboard objects,
// log their contents or transmit the backup. Ownership of an HGLOBAL transfers only on success.
internal sealed class ClipboardPaste
{
    private const int BackupLimit = 32 * 1024 * 1024;
    private const int FormatLimit = 128;
    private const uint UnicodeText = 13;
    private const string RestoreError = "无法恢复原剪贴板；粘贴可能已执行，请勿重放输入";

    private sealed class Block(uint format, nint handle) : IDisposable
    {
        private nint memory = handle;
        internal static Block Allocate(uint format, ReadOnlySpan<byte> bytes)
        {
            var copy = Win32.GlobalAlloc(0x42 /* GMEM_MOVEABLE | GMEM_ZEROINIT */, (nuint)bytes.Length);
            if (copy == 0) throw new NativeFailure("CLIPBOARD_UNAVAILABLE", "剪贴板内存不足");
            var pointer = Win32.GlobalLock(copy);
            if (pointer == 0)
            {
                Win32.GlobalFree(copy);
                throw new NativeFailure("CLIPBOARD_UNAVAILABLE", "无法锁定剪贴板内存");
            }
            try { unsafe { bytes.CopyTo(new Span<byte>((void*)pointer, bytes.Length)); } }
            finally { Win32.GlobalUnlock(copy); }
            return new Block(format, copy);
        }

        internal bool Publish()
        {
            if (Win32.SetClipboardData(format, memory) == 0) return false;
            memory = 0;
            return true;
        }

        public void Dispose()
        {
            if (memory == 0) return;
            var pointer = Win32.GlobalLock(memory);
            if (pointer != 0)
            {
                unsafe { CryptographicOperations.ZeroMemory(new Span<byte>((void*)pointer, (int)Win32.GlobalSize(memory))); }
                Win32.GlobalUnlock(memory);
            }
            Win32.GlobalFree(memory);
            memory = 0;
        }
    }

    private sealed class Snapshot : IDisposable
    {
        private readonly List<Block> blocks = [];
        private uint sequence;
        private nint owner;
        private bool Unchanged => Win32.GetClipboardOwner() == owner && Win32.GetClipboardSequenceNumber() == sequence;

        private void Save()
        {
            var formats = new List<uint>();
            uint format = 0;
            while ((format = Win32.EnumClipboardFormats(format)) != 0)
            {
                if (formats.Count == FormatLimit) throw UnsafeBackup();
                formats.Add(format);
            }
            if (Marshal.GetLastWin32Error() != 0) throw UnsafeBackup();
            int remaining = BackupLimit;
            foreach (var id in formats)
            {
                // Windows can synthesize CF_BITMAP from a saved DIB. Do not copy GDI handles,
                // metafiles or private/owner-display references as if they were byte blocks.
                if (id == 2 && (formats.Contains(8) || formats.Contains(17))) continue;
                if (id is not (1 or 4 or 5 or 6 or 7 or 8 or 10 or 11 or 12 or 13 or 15 or 16 or 17 or 129 or >= 0xc000))
                    throw UnsafeBackup();
                var data = Win32.GetClipboardData(id);
                if (data == 0) throw UnsafeBackup();
                var size = Win32.GlobalSize(data);
                if (size == 0 || size > (nuint)remaining) throw UnsafeBackup();
                remaining -= (int)size;
                var pointer = Win32.GlobalLock(data);
                if (pointer == 0) throw UnsafeBackup();
                try { unsafe { blocks.Add(Block.Allocate(id, new ReadOnlySpan<byte>((void*)pointer, (int)size))); } }
                finally { Win32.GlobalUnlock(data); }
            }
        }

        private static NativeFailure UnsafeBackup() => new("CLIPBOARD_UNSUPPORTED",
            "当前剪贴板包含无法安全备份的格式或超过 32 MiB，未替换；纯文本可用 paste=false");

        private void RestoreLocked()
        {
            if (!Win32.EmptyClipboard()) throw new NativeFailure("CLIPBOARD_RESTORE_FAILED", RestoreError);
            var ok = true;
            foreach (var block in blocks) ok &= block.Publish();
            if (!ok) throw new NativeFailure("CLIPBOARD_RESTORE_FAILED", RestoreError);
        }

        internal void Install(nint handle, Block payload, RequestContext context)
        {
            owner = handle;
            if (!Win32.OpenClipboard(owner)) throw new NativeFailure("CLIPBOARD_BUSY", "剪贴板正被占用，未粘贴");
            try
            {
                Save();
                context.Check();
                if (!Win32.EmptyClipboard()) throw new NativeFailure("CLIPBOARD_UNAVAILABLE", "Windows 拒绝替换剪贴板");
                try
                {
                    if (!payload.Publish()) throw new NativeFailure("CLIPBOARD_UNAVAILABLE", "Windows 拒绝写入剪贴板");
                }
                catch { RestoreLocked(); throw; }
            }
            finally { Win32.CloseClipboard(); }
            // CloseClipboard may synthesize text formats and advance the sequence number.
            sequence = Win32.GetClipboardSequenceNumber();
        }

        internal void RequireUnchanged()
        {
            if (!Unchanged) throw new NativeFailure("CLIPBOARD_CHANGED", "剪贴板已被其他应用更新，未发送粘贴快捷键");
        }

        // null: temporarily busy. false: another writer superseded us, leave it alone.
        internal bool? TryRestore()
        {
            if (!Win32.OpenClipboard(owner)) return null;
            try
            {
                if (!Unchanged) return false;
                RestoreLocked();
                return true;
            }
            finally { Win32.CloseClipboard(); }
        }

        public void Dispose() { foreach (var block in blocks) block.Dispose(); }
    }

    internal async Task<bool> Paste(WindowState window, string text, string format, int maximumBytes, RequestContext context)
    {
        if (text.Contains('\0')) throw new NativeFailure("INVALID_ARGUMENT", "粘贴内容不能包含 NUL");
        var bytes = format == "html" ? HtmlClipboard.Encode(text) : Encoding.Unicode.GetBytes(text + "\0");
        if (bytes.Length > maximumBytes) throw new NativeFailure("CLIPBOARD_LIMIT", "粘贴内容过大");
        var id = format == "html" ? Win32.RegisterClipboardFormat("HTML Format") : UnicodeText;
        if (id == 0) throw new NativeFailure("CLIPBOARD_UNAVAILABLE", "无法注册 HTML 格式");
        using var payload = Block.Allocate(id, bytes);
        CryptographicOperations.ZeroMemory(bytes);
        using var snapshot = new Snapshot();
        // The STA dispatcher checks cancellation again *after* each delegate. Once installed,
        // the snapshot must reach the finally block even on cancellation or disconnect.
        await context.Sta.Invoke(control => {
            context.Check();
            snapshot.Install(control.Handle, payload, context);
            return true;
        }, CancellationToken.None);
        bool? restored = null;
        var attempted = false;
        try
        {
            await context.Sta.Invoke(_ => {
                DesktopSession.RequireInteractive();
                if (!window.IsCurrent) throw new NativeFailure("WINDOW_CHANGED", "粘贴目标已失效");
                snapshot.RequireUnchanged();
                attempted = true;
                Input.PressWindowVk(window, Forms.Keys.V, false, [Forms.Keys.ControlKey], context);
                return true;
            }, context.Cancellation);
        }
        finally
        {
            // Ctrl+V is posted asynchronously. Let the receiver consume it before restoring;
            // a clipboard lock held by another process must never be forcibly broken.
            if (attempted) await Task.Delay(350, CancellationToken.None);
            for (int i = 0; i < 40 && restored == null; i++)
            {
                if (i != 0) await Task.Delay(50, CancellationToken.None);
                restored = await context.Sta.Invoke(_ => snapshot.TryRestore(), CancellationToken.None);
            }
            if (restored == null) throw new NativeFailure("CLIPBOARD_RESTORE_FAILED", RestoreError);
        }
        return restored == true;
    }
}
