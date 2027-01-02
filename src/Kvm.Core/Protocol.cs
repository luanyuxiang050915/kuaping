using System.Buffers.Binary;
using System.Text;

namespace Kvm.Core;

public enum MessageType : byte
{
    Hello = 1,
    Challenge = 2,
    Auth = 3,
    AuthOk = 4,
    AuthFail = 5,
    PairRequired = 6,
    PairProof = 7,
    PairOk = 8,
    PairFail = 9,

    Key = 0x10,
    MouseMove = 0x11,
    MouseButton = 0x12,
    MouseWheel = 0x13,
    ReleaseAll = 0x14,
    Heartbeat = 0x15,
    HeartbeatAck = 0x16,
    ControlState = 0x17,
    ClipText = 0x18,
    ClipImage = 0x19,
    FileBegin = 0x1A,
    FileChunk = 0x1B,
    FileEnd = 0x1C,
    EdgeCross = 0x1D,
}

public enum MouseButtonId : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

public readonly record struct KeyEvent(bool Down, bool Extended, ushort Vk, ushort Scan);
public readonly record struct MouseMoveEvent(short Dx, short Dy);
public readonly record struct MouseButtonEvent(MouseButtonId Button, bool Down);
public readonly record struct MouseWheelEvent(short Delta, bool Horizontal);

/// <summary>
/// 帧格式: [int32 长度, 含类型字节][byte 类型][payload]。
/// 热路径(键鼠事件)用 Span 写入，零分配；控制面用 MessageBuilder。
/// </summary>
public static class Frames
{
    public const int HeaderSize = 5;
    public const int MaxPayloadSize = 24 * 1024 * 1024; // 剪贴板图片可能较大

    public static int WriteHeader(Span<byte> dst, MessageType type, int payloadLen)
    {
        BinaryPrimitives.WriteInt32LittleEndian(dst, 1 + payloadLen);
        dst[4] = (byte)type;
        return HeaderSize + payloadLen;
    }

    public static int WriteKey(Span<byte> dst, in KeyEvent e)
    {
        WriteHeader(dst, MessageType.Key, 5);
        dst[5] = (byte)((e.Down ? 1 : 0) | (e.Extended ? 2 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6), e.Vk);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(8), e.Scan);
        return 10;
    }

    public static int WriteMouseMove(Span<byte> dst, short dx, short dy)
    {
        WriteHeader(dst, MessageType.MouseMove, 4);
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(5), dx);
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(7), dy);
        return 9;
    }

    public static int WriteMouseButton(Span<byte> dst, in MouseButtonEvent e)
    {
        WriteHeader(dst, MessageType.MouseButton, 2);
        dst[5] = (byte)e.Button;
        dst[6] = (byte)(e.Down ? 1 : 0);
        return 7;
    }

    public static int WriteMouseWheel(Span<byte> dst, in MouseWheelEvent e)
    {
        WriteHeader(dst, MessageType.MouseWheel, 3);
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(5), e.Delta);
        dst[7] = (byte)(e.Horizontal ? 1 : 0);
        return 8;
    }

    public static int WriteReleaseAll(Span<byte> dst) => WriteHeader(dst, MessageType.ReleaseAll, 0);

    public static int WriteHeartbeat(Span<byte> dst, uint seq)
    {
        WriteHeader(dst, MessageType.Heartbeat, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(5), seq);
        return 9;
    }

    public static int WriteHeartbeatAck(Span<byte> dst, uint seq)
    {
        WriteHeader(dst, MessageType.HeartbeatAck, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(5), seq);
        return 9;
    }

    public static int WriteControlState(Span<byte> dst, bool remote)
    {
        WriteHeader(dst, MessageType.ControlState, 1);
        dst[5] = (byte)(remote ? 1 : 0);
        return 6;
    }

    /// <summary>文件开始：负载 = [uint16 名称长度][UTF8 名称][int64 字节数]。</summary>
    public static int WriteFileBegin(Span<byte> dst, string fileName, long size)
    {
        var name = Encoding.UTF8.GetBytes(fileName ?? "");
        if (name.Length > 512) name = name[..512];
        int payload = 2 + name.Length + 8;
        WriteHeader(dst, MessageType.FileBegin, payload);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(5), (ushort)name.Length);
        name.CopyTo(dst.Slice(7));
        BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(7 + name.Length), size);
        return HeaderSize + payload;
    }

    /// <summary>文件分块头：返回 5 + dataLength，调用方把数据拷到 5 之后。</summary>
    public static int WriteFileChunkHeader(Span<byte> dst, int dataLength)
    {
        WriteHeader(dst, MessageType.FileChunk, dataLength);
        return HeaderSize + dataLength;
    }

    public static int WriteFileEnd(Span<byte> dst) => WriteHeader(dst, MessageType.FileEnd, 0);

    /// <summary>
    /// 边缘穿越：direction 0 = 笔记本进入台式机（放置台式机光标），1 = 台式机退回笔记本。
    /// ratio 为沿边位置比例 0..1（笔记本光标在屏幕上的横向比例），负数表示未提供（按边中点落点）。
    /// </summary>
    public static int WriteEdgeCross(Span<byte> dst, byte direction, float ratio = -1f)
    {
        WriteHeader(dst, MessageType.EdgeCross, 5);
        dst[5] = direction;
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(6), ratio);
        return 10;
    }

    // ---- 解码 ----

    public static KeyEvent ReadKey(ReadOnlySpan<byte> p)
    {
        if (p.Length < 5) throw new InvalidDataException("Key payload too short");
        byte flags = p[0];
        return new KeyEvent((flags & 1) != 0, (flags & 2) != 0,
            BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(1)),
            BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(3)));
    }

    public static MouseMoveEvent ReadMouseMove(ReadOnlySpan<byte> p)
    {
        if (p.Length < 4) throw new InvalidDataException("MouseMove payload too short");
        return new MouseMoveEvent(
            BinaryPrimitives.ReadInt16LittleEndian(p),
            BinaryPrimitives.ReadInt16LittleEndian(p.Slice(2)));
    }

    public static MouseButtonEvent ReadMouseButton(ReadOnlySpan<byte> p)
    {
        if (p.Length < 2) throw new InvalidDataException("MouseButton payload too short");
        if (p[0] > (byte)MouseButtonId.X2) throw new InvalidDataException("Unknown mouse button");
        return new MouseButtonEvent((MouseButtonId)p[0], p[1] != 0);
    }

    public static MouseWheelEvent ReadMouseWheel(ReadOnlySpan<byte> p)
    {
        if (p.Length < 3) throw new InvalidDataException("MouseWheel payload too short");
        return new MouseWheelEvent(BinaryPrimitives.ReadInt16LittleEndian(p), p[2] != 0);
    }

    public static uint ReadUInt32(ReadOnlySpan<byte> p)
    {
        if (p.Length < 4) throw new InvalidDataException("UInt32 payload too short");
        return BinaryPrimitives.ReadUInt32LittleEndian(p);
    }

    public static byte ReadByte(ReadOnlySpan<byte> p)
    {
        if (p.Length < 1) throw new InvalidDataException("Byte payload too short");
        return p[0];
    }

    public static void ReadFileBegin(ReadOnlySpan<byte> p, out string fileName, out long size)
    {
        if (p.Length < 10) throw new InvalidDataException("FileBegin payload too short");
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(p);
        if (p.Length < 2 + nameLen + 8) throw new InvalidDataException("FileBegin payload truncated");
        fileName = Encoding.UTF8.GetString(p.Slice(2, nameLen));
        size = BinaryPrimitives.ReadInt64LittleEndian(p.Slice(2 + nameLen));
    }

    public static byte ReadEdgeCross(ReadOnlySpan<byte> p) => ReadByte(p);

    /// <summary>读边缘穿越帧：direction + 可选的沿边比例（老版本只有 1 字节 direction，此时 ratio 返回 -1）。</summary>
    public static (byte Direction, float Ratio) ReadEdgeCrossEx(ReadOnlySpan<byte> p)
    {
        byte dir = ReadByte(p);
        float ratio = -1f;
        if (p.Length >= 5)
        {
            ratio = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(1));
            if (float.IsNaN(ratio) || float.IsInfinity(ratio)) ratio = -1f;
        }
        return (dir, ratio);
    }
}

public sealed class MessageBuilder
{
    private readonly List<byte> _buf = new(64);

    public MessageBuilder Byte(byte v)
    {
        _buf.Add(v);
        return this;
    }

    public MessageBuilder UInt16(ushort v)
    {
        _buf.Add((byte)v);
        _buf.Add((byte)(v >> 8));
        return this;
    }

    public MessageBuilder Bytes(ReadOnlySpan<byte> b)
    {
        for (int i = 0; i < b.Length; i++) _buf.Add(b[i]);
        return this;
    }

    public MessageBuilder String(string s)
    {
        var b = Encoding.UTF8.GetBytes(s ?? "");
        if (b.Length > ushort.MaxValue) throw new ArgumentException("string too long");
        UInt16((ushort)b.Length);
        return Bytes(b);
    }

    public byte[] Build(MessageType type)
    {
        var frame = new byte[Frames.HeaderSize + _buf.Count];
        Frames.WriteHeader(frame, type, _buf.Count);
        _buf.CopyTo(frame, Frames.HeaderSize);
        return frame;
    }
}

public ref struct PayloadReader
{
    private readonly ReadOnlySpan<byte> _s;
    private int _pos;

    public PayloadReader(ReadOnlySpan<byte> s)
    {
        _s = s;
        _pos = 0;
    }

    public int Remaining => _s.Length - _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _pos + n > _s.Length) throw new InvalidDataException("payload truncated");
        var r = _s.Slice(_pos, n);
        _pos += n;
        return r;
    }

    public byte Byte() => Take(1)[0];
    public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public byte[] Bytes(int n) => Take(n).ToArray();

    public string String()
    {
        int len = UInt16();
        return Encoding.UTF8.GetString(Take(len));
    }
}

/// <summary>
/// 控制面消息解析。集中放在同步方法里，避免 async 方法中出现 ref struct 局部变量。
/// </summary>
public static class MessageParser
{
    public static (byte Version, string ClientName, byte[] Nonce) ParseHello(ReadOnlyMemory<byte> payload)
    {
        var pr = new PayloadReader(payload.Span);
        return (pr.Byte(), pr.String(), pr.Bytes(Handshake.NonceSize));
    }

    public static (string ServerName, byte[] Nonce) ParseChallenge(ReadOnlyMemory<byte> payload)
    {
        var pr = new PayloadReader(payload.Span);
        return (pr.String(), pr.Bytes(Handshake.NonceSize));
    }

    public static (string ServerName, byte[] Salt, byte[] Nonce) ParsePairRequired(ReadOnlyMemory<byte> payload)
    {
        var pr = new PayloadReader(payload.Span);
        var name = pr.String();
        var salt = pr.Bytes(16);
        var nonce = pr.Bytes(Handshake.NonceSize);
        return (name, salt, nonce);
    }

    public static byte[] ParseProof(ReadOnlyMemory<byte> payload)
    {
        var pr = new PayloadReader(payload.Span);
        return pr.Bytes(Handshake.ProofSize);
    }
}
