using System.Buffers.Binary;

namespace Kvm.Core;

/// <summary>
/// 从流中按帧读取消息。返回的 payload 指向内部复用缓冲区，下一次 ReadAsync 之前有效。
/// </summary>
public sealed class FrameReader
{
    private readonly Stream _stream;
    private readonly byte[] _lenBuf = new byte[4];
    private byte[] _buf = new byte[4096];

    public FrameReader(Stream stream)
    {
        _stream = stream;
    }

    public async ValueTask<(MessageType Type, ReadOnlyMemory<byte> Payload)> ReadAsync(CancellationToken ct)
    {
        await _stream.ReadExactlyAsync(_lenBuf, ct).ConfigureAwait(false);
        int len = BinaryPrimitives.ReadInt32LittleEndian(_lenBuf);
        if (len < 1 || len > Frames.MaxPayloadSize + 1)
            throw new InvalidDataException($"非法帧长度 {len}");

        if (_buf.Length < len)
            _buf = new byte[Math.Max(len, _buf.Length * 2)];

        await _stream.ReadExactlyAsync(_buf.AsMemory(0, len), ct).ConfigureAwait(false);

        var type = (MessageType)_buf[0];
        return (type, _buf.AsMemory(1, len - 1));
    }
}
