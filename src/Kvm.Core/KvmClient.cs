using System.Net.Sockets;

namespace Kvm.Core;

public sealed class ConnectResult
{
    public required KvmClient Client { get; init; }
    public required byte[] Key { get; init; }
    public required bool NewlyPaired { get; init; }
    public required string PeerName { get; init; }
}

/// <summary>
/// 控制端（笔记本）到被控端的连接。握手完成后在后台跑收包循环和心跳，发送接口线程安全。
/// </summary>
public sealed class KvmClient : IAsyncDisposable
{
    private const int HeartbeatIntervalMs = 1000;
    private const int HeartbeatTimeoutMs = 4000;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly FrameReader _reader;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _fileSendLock = new(1, 1);
    private readonly FileReceiver _files;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _hbBuf = new byte[16];
    private Task? _recvTask;
    private Task? _hbTask;
    private volatile bool _connected;
    private long _lastAckMs;
    private int _closed;
    private uint _hbSeq;
    private volatile bool _disposed;

    public bool IsConnected => _connected;
    public string PeerName { get; }
    public event Action? Disconnected;
    public event Action<ClipboardFormat, byte[]>? ClipboardReceived;
    public event Action<string>? FileReceived;
    /// <summary>边缘穿越：参数为 (direction, 沿边比例 ratio，-1 表示未指定)。</summary>
    public event Action<byte, float>? EdgeCrossed;

    private KvmClient(TcpClient tcp, NetworkStream stream, FrameReader reader, string peerName, string? receiveDirectory)
    {
        _tcp = tcp;
        _stream = stream;
        _reader = reader;
        PeerName = peerName;
        _files = new FileReceiver(receiveDirectory);
        _files.FileCompleted += path =>
        {
            try { FileReceived?.Invoke(path); } catch { }
        };
    }

    public static async Task<ConnectResult> ConnectAsync(
        string host, int port, string clientName, byte[]? storedKey, string? pin, CancellationToken ct,
        string? receiveDirectory = null)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

        try
        {
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        var stream = tcp.GetStream();
        var reader = new FrameReader(stream);
        try
        {
            var nonceC = Handshake.RandomBytes(Handshake.NonceSize);
            await WriteFrameAsync(stream,
                new MessageBuilder().Byte(Handshake.ProtocolVersion).String(clientName).Bytes(nonceC).Build(MessageType.Hello),
                timeoutCts.Token).ConfigureAwait(false);

            var (type, payload) = await reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);

            string peerName;
            byte[] nonceS;
            byte[]? salt = null;
            if (type == MessageType.Challenge)
            {
                (peerName, nonceS) = MessageParser.ParseChallenge(payload);
            }
            else if (type == MessageType.PairRequired)
            {
                (peerName, salt, nonceS) = MessageParser.ParsePairRequired(payload);
            }
            else if (type == MessageType.PairFail)
            {
                // 台式机端在配对确认框里点了「拒绝」
                throw new PairingRejectedException();
            }
            else
            {
                throw new KvmProtocolException($"握手阶段收到意外消息 {type}");
            }

            byte[] key;
            bool newlyPaired = false;

            if (type == MessageType.PairRequired)
            {
                if (string.IsNullOrWhiteSpace(pin))
                    throw new PairingRequiredException();

                // 台式机端可能弹出确认框等用户点「允许」，这里给配对阶段留足时间
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(75));
                key = Handshake.DeriveKeyFromPin(pin.Trim(), salt!);
                var proof = Handshake.ComputeProof(key, Handshake.LabelPair, nonceC, nonceS);
                await WriteFrameAsync(stream, new MessageBuilder().Bytes(proof).Build(MessageType.PairProof),
                    timeoutCts.Token).ConfigureAwait(false);

                var (t2, _) = await reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                if (t2 == MessageType.PairFail) throw new PairingFailedException();
                if (t2 != MessageType.PairOk) throw new KvmProtocolException($"配对阶段收到意外消息 {t2}");
                newlyPaired = true;
            }
            else
            {
                if (storedKey is null || storedKey.Length != Handshake.KeySize)
                    throw new PairingRequiredException();

                key = storedKey;
                var proof = Handshake.ComputeProof(key, Handshake.LabelAuth, nonceC, nonceS);
                await WriteFrameAsync(stream, new MessageBuilder().Bytes(proof).Build(MessageType.Auth),
                    timeoutCts.Token).ConfigureAwait(false);

                var (t2, p2) = await reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                if (t2 == MessageType.AuthFail) throw new AuthenticationFailedException();
                if (t2 != MessageType.AuthOk) throw new KvmProtocolException($"认证阶段收到意外消息 {t2}");

                var serverProof = MessageParser.ParseProof(p2);
                if (!Handshake.VerifyProof(key, Handshake.LabelOk, nonceS, nonceC, serverProof))
                    throw new KvmProtocolException("对端身份校验失败");
            }

            var client = new KvmClient(tcp, stream, reader, peerName, receiveDirectory);
            client.Start();
            return new ConnectResult { Client = client, Key = key, NewlyPaired = newlyPaired, PeerName = peerName };
        }
        catch
        {
            try { tcp.Close(); } catch { }
            throw;
        }
    }

    private void Start()
    {
        _lastAckMs = Environment.TickCount64;
        _connected = true;
        _recvTask = Task.Run(ReceiveLoopAsync);
        _hbTask = Task.Run(HeartbeatLoopAsync);
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken ct)
    {
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (type, payload) = await _reader.ReadAsync(_cts.Token).ConfigureAwait(false);
                switch (type)
                {
                    case MessageType.HeartbeatAck:
                        Volatile.Write(ref _lastAckMs, Environment.TickCount64);
                        break;
                    case MessageType.Heartbeat:
                    {
                        var seq = Frames.ReadUInt32(payload.Span);
                        var ack = new byte[16];
                        int n = Frames.WriteHeartbeatAck(ack, seq);
                        await SendAsync(ack.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
                        break;
                    }
                    case MessageType.ClipText:
                        RaiseClipboard(ClipboardFormat.Text, payload);
                        break;
                    case MessageType.ClipImage:
                        RaiseClipboard(ClipboardFormat.Image, payload);
                        break;
                    case MessageType.FileBegin:
                    {
                        Frames.ReadFileBegin(payload.Span, out string fileName, out long size);
                        _files.Begin(fileName, size);
                        break;
                    }
                    case MessageType.FileChunk:
                        _files.Chunk(payload.Span);
                        break;
                    case MessageType.FileEnd:
                        _files.End();
                        break;
                    case MessageType.EdgeCross:
                        {
                            var (dir, ratio) = Frames.ReadEdgeCrossEx(payload.Span);
                            RaiseEdge(dir, ratio);
                            break;
                        }
                    default:
                        break; // 其他消息忽略，保持向前兼容
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            _files.Abort();
            MarkDisconnected();
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(HeartbeatIntervalMs, _cts.Token).ConfigureAwait(false);
                int n = Frames.WriteHeartbeat(_hbBuf, ++_hbSeq);
                await SendAsync(_hbBuf.AsMemory(0, n), _cts.Token).ConfigureAwait(false);

                if (Environment.TickCount64 - Volatile.Read(ref _lastAckMs) > HeartbeatTimeoutMs)
                {
                    MarkDisconnected();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            MarkDisconnected();
        }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>热路径同步发送：由 InputSender 线程独占调用，一次 Write 发一整批帧。</summary>
    public void SendBlocking(ReadOnlySpan<byte> data)
    {
        if (!_connected) return;
        try
        {
            _sendLock.Wait();
            try
            {
                _stream.Write(data);
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (Exception)
        {
            MarkDisconnected();
        }
    }

    private void RaiseClipboard(ClipboardFormat format, ReadOnlyMemory<byte> payload)
    {
        var handler = ClipboardReceived;
        if (handler is null) return;
        try { handler(format, payload.ToArray()); }
        catch { }
    }

    private void RaiseEdge(byte direction, float ratio)
    {
        var handler = EdgeCrossed;
        if (handler is null) return;
        try { handler(direction, ratio); }
        catch { }
    }

    /// <summary>把本机文件发给台式机。大文件按 256KB 分块发送，块间可插入输入帧，不会卡住键鼠。</summary>
    public async Task<bool> SendFileAsync(string path)
    {
        if (!_connected) return false;
        FileInfo fi;
        try { fi = new FileInfo(path); } catch { return false; }
        if (!fi.Exists || fi.Length > FileReceiver.MaxFileSize) return false;

        try
        {
            await _fileSendLock.WaitAsync(_cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }

        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                FileReceiver.ChunkSize, useAsync: true);
            var head = new byte[Frames.HeaderSize + 2 + 512 + 8];
            int n = Frames.WriteFileBegin(head, fi.Name, fs.Length);
            await SendAsync(head.AsMemory(0, n), _cts.Token).ConfigureAwait(false);

            var buf = new byte[Frames.HeaderSize + FileReceiver.ChunkSize];
            int read;
            while ((read = await fs.ReadAsync(buf.AsMemory(Frames.HeaderSize, FileReceiver.ChunkSize), _cts.Token).ConfigureAwait(false)) > 0)
            {
                Frames.WriteFileChunkHeader(buf, read);
                await SendAsync(buf.AsMemory(0, Frames.HeaderSize + read), _cts.Token).ConfigureAwait(false);
            }

            var end = new byte[Frames.HeaderSize];
            Frames.WriteFileEnd(end);
            await SendAsync(end, _cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _fileSendLock.Release();
        }
    }

    /// <summary>把剪贴板内容发给被控端。大块数据走异步锁，不占用输入发送线程。</summary>
    public async Task<bool> SendClipboardAsync(ClipboardContent content)
    {
        if (!_connected) return false;
        var body = content.EncodePayload();
        if (body.Length > Frames.MaxPayloadSize) return false;
        var frame = new byte[Frames.HeaderSize + body.Length];
        Frames.WriteHeader(frame, content.Format == ClipboardFormat.Text ? MessageType.ClipText : MessageType.ClipImage, body.Length);
        Buffer.BlockCopy(body, 0, frame, Frames.HeaderSize, body.Length);
        try
        {
            await SendAsync(frame, _cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void MarkDisconnected()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _connected = false;
        try { _cts.Cancel(); } catch { }
        try { _tcp.Close(); } catch { }
        if (!_disposed)
        {
            try { Disconnected?.Invoke(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _connected = false;
            try { _cts.Cancel(); } catch { }
            try { _tcp.Close(); } catch { }
        }

        if (_recvTask is not null) { try { await _recvTask.ConfigureAwait(false); } catch { } }
        if (_hbTask is not null) { try { await _hbTask.ConfigureAwait(false); } catch { } }
        try { _cts.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
        try { _fileSendLock.Dispose(); } catch { }
        try { _files.Dispose(); } catch { }
    }
}
