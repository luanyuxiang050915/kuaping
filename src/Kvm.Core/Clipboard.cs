using System.Text;

namespace Kvm.Core;

public enum ClipboardFormat : byte
{
    Text = 0,
    Image = 1, // CF_DIB 原始字节
}

/// <summary>一次剪贴板内容（文本或图片）。</summary>
public sealed class ClipboardContent
{
    public ClipboardFormat Format { get; }
    public string? Text { get; }
    public byte[]? Data { get; }

    private ClipboardContent(ClipboardFormat format, string? text, byte[]? data)
    {
        Format = format;
        Text = text;
        Data = data;
    }

    public static ClipboardContent FromText(string text) => new(ClipboardFormat.Text, text, null);
    public static ClipboardContent FromImage(byte[] dib) => new(ClipboardFormat.Image, null, dib);

    public int PayloadLength => Format == ClipboardFormat.Text
        ? Encoding.UTF8.GetByteCount(Text ?? "")
        : Data?.Length ?? 0;

    public byte[] EncodePayload() => Format == ClipboardFormat.Text
        ? Encoding.UTF8.GetBytes(Text ?? "")
        : Data ?? Array.Empty<byte>();

    public static ClipboardContent? FromPayload(ClipboardFormat format, byte[] payload)
    {
        if (format == ClipboardFormat.Text) return FromText(Encoding.UTF8.GetString(payload));
        return payload.Length > 0 ? FromImage(payload) : null;
    }
}
