using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Kvm.Core;

namespace Kvm.App;

/// <summary>
/// 剪贴板同步：监听本机剪贴板变化（文本 / 图片）并转成 ClipboardContent 交给上层发送；
/// 也负责把对端发来的内容写回本机剪贴板。全部方法都在 UI（STA）线程上调用。
/// 防回环：写入对端内容后记录剪贴板序列号，随后由自己写入触发的 WM_CLIPBOARDUPDATE 直接忽略。
/// </summary>
internal sealed class ClipboardSync : NativeWindow, IDisposable
{
    private readonly Func<bool> _enabled;
    private uint _ignoreSequence;
    private bool _disposed;

    /// <summary>本机剪贴板发生变化（且不是由对端写入引起的）。</summary>
    public event Action<ClipboardContent>? LocalChanged;

    /// <summary>本机复制了文件（资源管理器里 Ctrl+C 等），参数是文件完整路径列表。</summary>
    public event Action<string[]>? FilesCopied;

    public ClipboardSync(Func<bool> enabled)
    {
        _enabled = enabled;
        CreateHandle(new CreateParams
        {
            Caption = "LaptopKvmClipboard",
            Parent = new IntPtr(-3), // HWND_MESSAGE：只收消息、不显示的窗口
        });
        if (!Native.AddClipboardFormatListener(Handle))
            Log.Warn($"注册剪贴板监听失败，错误码 {Marshal.GetLastWin32Error()}");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_CLIPBOARDUPDATE)
        {
            OnClipboardUpdate();
            return;
        }
        base.WndProc(ref m);
    }

    private void OnClipboardUpdate()
    {
        if (_disposed) return;
        try
        {
            uint seq = Native.GetClipboardSequenceNumber();
            if (seq == 0 || seq == _ignoreSequence) return; // 自己刚写入的，不回发
            if (!_enabled()) return;

            // 复制的文件优先：资源管理器复制文件时剪贴板里是 CF_HDROP，交给文件传输通道
            var files = TryClipboard(ReadFileList);
            if (files is { Length: > 0 })
            {
                FilesCopied?.Invoke(files);
                return;
            }

            var content = ReadLocal();
            if (content is null) return; // 文件列表等不支持的格式直接忽略
            LocalChanged?.Invoke(content);
        }
        catch (Exception ex)
        {
            Log.Warn("读取本机剪贴板失败: " + ex.Message);
        }
    }

    private static string[]? ReadFileList()
    {
        if (!Clipboard.ContainsFileDropList()) return null;
        var list = Clipboard.GetFileDropList();
        if (list is null || list.Count == 0) return null;
        var arr = new string[list.Count];
        list.CopyTo(arr, 0);
        return arr;
    }

    /// <summary>把收到的文件写回本机剪贴板（文件列表），这样在本机 Ctrl+V 就能直接粘贴这些文件。</summary>
    public void ApplyReceivedFiles(IReadOnlyList<string> paths)
    {
        if (_disposed || paths.Count == 0) return;
        try
        {
            var list = new System.Collections.Specialized.StringCollection();
            foreach (var p in paths)
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) list.Add(p);
            if (list.Count == 0) return;

            for (int i = 0; i < 10; i++)
            {
                try
                {
                    Clipboard.SetFileDropList(list);
                    break;
                }
                catch (ExternalException) when (i < 9)
                {
                    Thread.Sleep(30);
                }
            }
            _ignoreSequence = Native.GetClipboardSequenceNumber();
        }
        catch (Exception ex)
        {
            Log.Warn("写入文件剪贴板失败: " + ex.Message);
        }
    }

    /// <summary>把对端发来的剪贴板内容写入本机。</summary>
    public void ApplyRemote(ClipboardContent content)
    {
        if (_disposed) return;
        try
        {
            if (content.Format == ClipboardFormat.Text)
            {
                string text = content.Text ?? "";
                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true, 10, 30);
            }
            else if (content.Format == ClipboardFormat.Image && content.Data is { Length: > 0 })
            {
                using var bmp = DibToBitmap(content.Data);
                if (bmp is null) return;
                SetImageWithRetry(bmp);
            }
            else
            {
                return;
            }

            _ignoreSequence = Native.GetClipboardSequenceNumber();
            Log.Info($"已写入对端剪贴板（{content.Format}，{content.PayloadLength} 字节）");
        }
        catch (Exception ex)
        {
            Log.Warn("写入剪贴板失败: " + ex.Message);
        }
    }

    private static void SetImageWithRetry(Bitmap bmp)
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                Clipboard.SetImage(bmp);
                return;
            }
            catch (ExternalException) when (i < 9)
            {
                Thread.Sleep(30); // 剪贴板被其他程序占用，稍后重试
            }
        }
    }

    // ---------------- 读取本机剪贴板 ----------------

    private static ClipboardContent? ReadLocal()
    {
        // 文本优先：从 Word / 网页复制时往往同时带文本和图片，文本更有用
        if (TryClipboard(() => Clipboard.ContainsText(TextDataFormat.UnicodeText)))
        {
            string text = TryClipboard(() => Clipboard.GetText(TextDataFormat.UnicodeText)) ?? "";
            if (text.Length > 0) return ClipboardContent.FromText(text);
        }

        var dib = TryClipboard(ReadDib);
        return dib is { Length: > 0 } ? ClipboardContent.FromImage(dib) : null;
    }

    private static byte[]? ReadDib()
    {
        var data = Clipboard.GetDataObject();
        if (data is null) return null;

        if (data.GetDataPresent(DataFormats.Dib))
        {
            var obj = data.GetData(DataFormats.Dib);
            if (obj is Stream s)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                if (ms.Length > 0) return ms.ToArray();
            }
            else if (obj is byte[] b && b.Length > 0)
            {
                return b;
            }
        }

        if (Clipboard.ContainsImage())
        {
            using var img = Clipboard.GetImage();
            if (img is not null) return BitmapToDib(img);
        }
        return null;
    }

    private static T? TryClipboard<T>(Func<T?> action, int attempts = 6)
    {
        for (int i = 0; i < attempts; i++)
        {
            try { return action(); }
            catch (ExternalException) when (i < attempts - 1) { Thread.Sleep(15); }
        }
        return default;
    }

    // ---------------- CF_DIB <-> Bitmap ----------------

    /// <summary>Bitmap 存成 BMP 文件后去掉 14 字节文件头，剩下的就是 CF_DIB 数据。</summary>
    internal static byte[] BitmapToDib(Image bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Bmp);
        var all = ms.ToArray();
        if (all.Length <= 14) return Array.Empty<byte>();
        return all.AsSpan(14).ToArray();
    }

    /// <summary>给 CF_DIB 数据补上 BITMAPFILEHEADER，再交给 GDI+ 解码成 Bitmap。</summary>
    internal static Bitmap? DibToBitmap(byte[] dib)
    {
        if (dib.Length < 40) return null;
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if (headerSize < 40 || headerSize > dib.Length) return null;

        int bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16));
        int paletteBytes = 0;
        if (bitCount is > 0 and <= 8) paletteBytes = (1 << bitCount) * 4;
        else if (compression == 3 && headerSize == 40) paletteBytes = 12; // BI_BITFIELDS 的 3 个颜色掩码紧跟在头部后

        int offset = 14 + headerSize + paletteBytes;
        int fileSize = 14 + dib.Length;
        var file = new byte[fileSize];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), offset);
        Buffer.BlockCopy(dib, 0, file, 14, dib.Length);

        try
        {
            using var ms = new MemoryStream(file, writable: false);
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch (Exception ex)
        {
            Log.Warn("解码剪贴板图片失败: " + ex.Message);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (Handle != IntPtr.Zero)
            {
                Native.RemoveClipboardFormatListener(Handle);
                DestroyHandle();
            }
        }
        catch { }
    }
}
