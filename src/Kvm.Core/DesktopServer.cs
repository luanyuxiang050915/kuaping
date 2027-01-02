using System.Net;
using System.Net.Sockets;

namespace Kvm.Core;

/// <summary>
/// 被控端（台式机）：监听 TCP，完成握手后把收到的事件交给 IInputSink 注入本机。
/// 每个连接独立处理，断开时统一补发 ReleaseAll 防止卡键。
/// </summary>
public sealed class DesktopServer : IAsyncDisposable
{
    private readonly KvmConfig _cfg;
    private readonly IInputSink _sink;
    private readonly Action _save;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _pinLock = new();
    private Task? _acceptTask;
    private int _clients;
    private int _pinFailures;
    private int _disposed;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _fileSendLock = new(1, 1);
    private readonly FileReceiver _files;
    private NetworkStream? _activeStream;

    public event Action<string>? ClientConnected;
    public event Action<string>? ClientDisconnected;
    public event Action<string>? PinChanged;
    public event Action<bool>? ControlStateChanged;
    public event Action<ClipboardFormat, byte[]>? ClipboardReceived;
    public event Action<string>? FileReceived;
    /// <summary>边缘穿越：参数为 (direction, 沿边比例 ratio，-1 表示未指定)。</summary>
    public event Action<byte, float>? EdgeCrossed;

    /// <summary>新的笔记本请求配对时的确认回调（笔记本名称、对方 IP、当前配对码），返回是否允许。null 表示直接允许。</summary>
    public Func<string, string, string, bool>? ConfirmPairing { get; set; }

    public bool IsPaired => _cfg.PairKey is { Length: Handshake.KeySize };
    public bool HasClient => Volatile.Read(ref _clients) > 0;
    public int TcpPort => _cfg.TcpPort;

    public DateTime? PinExpiresUtc
    {
        get { lock (_pinLock) return _cfg.PairPinExpiresUtc; }
    }

    public DesktopServer(KvmConfig cfg, IInputSink sink, Action save, string? receiveDirectory = null)
    {
        _cfg = cfg;
        _sink = sink;
        _save = save;
        _listener = new TcpListener(IPAddress.Any, cfg.TcpPort);
        _files = new FileReceiver(receiveDirectory);
        _files.FileCompleted += path =>
        {
            try { FileReceived?.Invoke(path); } catch { }
        };
    }

    public void Start()
    {
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>返回当前有效的配对码；过期或 forceNew 时重新生成。</summary>
    public string EnsurePin(bool forceNew = false)
    {
        lock (_pinLock)
        {
            bool valid = !forceNew
                         && _cfg.PairPin is { Length: Handshake.PinLength }
                         && _cfg.PairSalt is { Length: 16 }
                         && _cfg.PairPinExpiresUtc > DateTime.UtcNow;
            if (valid) return _cfg.PairPin!;

            _cfg.PairPin = Handshake.GeneratePin();
            _cfg.PairSalt = Handshake.RandomBytes(16);
            _cfg.PairPinExpiresUtc = DateTime.UtcNow.AddMinutes(5);
            _pinFailures = 0;
            _save();
            var pin = _cfg.PairPin!;
            PinChanged?.Invoke(pin);
            return pin;
        }
    }

    public void Unpair()
    {
        lock (_pinLock)
        {
            _cfg.PairKey = null;
            _cfg.PairPin = null;
            _cfg.PairSalt = null;
            _cfg.PairPinExpiresUtc = null;
            _pinFailures = 0;
            _save();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(client, ct));
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        string clientName = "?";
        bool sessionStarted = false;
        NetworkStream? sessionStream = null;
        using var conn = tcp;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            sessionStream = stream;
            var reader = new FrameReader(stream);

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(8));

            // 1) Hello
            var (t, p) = await reader.ReadAsync(handshakeCts.Token).ConfigureAwait(false);
            if (t != MessageType.Hello) return;
            var hello = MessageParser.ParseHello(p);
            if (hello.Version != Handshake.ProtocolVersion) return;
            clientName = hello.ClientName;
            var nonceC = hello.Nonce;
            var nonceS = Handshake.RandomBytes(Handshake.NonceSize);

            // 2) 认证或配对
            byte[]? key = _cfg.PairKey;
            if (key is { Length: Handshake.KeySize })
            {
                await WriteFrameAsync(stream,
                    new MessageBuilder().String(_cfg.MachineName).Bytes(nonceS).Build(MessageType.Challenge),
                    handshakeCts.Token).ConfigureAwait(false);

                var (t2, p2) = await reader.ReadAsync(handshakeCts.Token).ConfigureAwait(false);
                if (t2 != MessageType.Auth) return;
                var proof = MessageParser.ParseProof(p2);
                if (!Handshake.VerifyProof(key, Handshake.LabelAuth, nonceC, nonceS, proof))
                {
                    await WriteFrameAsync(stream, new MessageBuilder().Build(MessageType.AuthFail), handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                var ok = Handshake.ComputeProof(key, Handshake.LabelOk, nonceS, nonceC);
                await WriteFrameAsync(stream, new MessageBuilder().Bytes(ok).Build(MessageType.AuthOk), handshakeCts.Token).ConfigureAwait(false);
            }
            else
            {
                string pin = EnsurePin();
                byte[] salt;
                lock (_pinLock) { salt = _cfg.PairSalt!; }

                // 新的笔记本请求配对：先在台式机上确认（显示设备名、IP 和配对码），拒绝则不透露盐值
                var confirm = ConfirmPairing;
                if (confirm != null)
                {
                    string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(60)); // 等用户在台式机上点确认
                    bool allowed;
                    try { allowed = confirm(clientName, remoteIp, pin); }
                    catch { allowed = false; }
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(8));
                    if (!allowed)
                    {
                        await WriteFrameAsync(stream, new MessageBuilder().Build(MessageType.PairFail), handshakeCts.Token).ConfigureAwait(false);
                        return;
                    }
                }

                await WriteFrameAsync(stream,
                    new MessageBuilder().String(_cfg.MachineName).Bytes(salt).Bytes(nonceS).Build(MessageType.PairRequired),
                    handshakeCts.Token).ConfigureAwait(false);

                var (t2, p2) = await reader.ReadAsync(handshakeCts.Token).ConfigureAwait(false);
                if (t2 != MessageType.PairProof) return;
                var proof = MessageParser.ParseProof(p2);

                var derived = Handshake.DeriveKeyFromPin(pin, salt);
                if (!Handshake.VerifyProof(derived, Handshake.LabelPair, nonceC, nonceS, proof))
                {
                    await WriteFrameAsync(stream, new MessageBuilder().Build(MessageType.PairFail), handshakeCts.Token).ConfigureAwait(false);
                    lock (_pinLock)
                    {
                        if (++_pinFailures >= 3)
                        {
                            _cfg.PairPin = null;
                            _cfg.PairPinExpiresUtc = null;
                            _save();
                        }
                    }
                    return;
                }

                lock (_pinLock)
                {
                    _cfg.PairKey = derived;
                    _cfg.PairPin = null;
                    _cfg.PairSalt = null;
                    _cfg.PairPinExpiresUtc = null;
                    _pinFailures = 0;
                    _save();
                }

                await WriteFrameAsync(stream, new MessageBuilder().Build(MessageType.PairOk), handshakeCts.Token).ConfigureAwait(false);
            }

            // 3) 会话
            _activeStream = stream;
            Interlocked.Increment(ref _clients);
            sessionStarted = true;
            ClientConnected?.Invoke(clientName);

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (!sessionCts.IsCancellationRequested)
            {
                sessionCts.CancelAfter(TimeSpan.FromSeconds(6)); // 客户端每 1 秒心跳，静默 6 秒视为断开
                var (type, payload) = await reader.ReadAsync(sessionCts.Token).ConfigureAwait(false);
                switch (type)
                {
                    case MessageType.Key:
                        _sink.Key(Frames.ReadKey(payload.Span));
                        break;
                    case MessageType.MouseMove:
                    {
                        var m = Frames.ReadMouseMove(payload.Span);
                        _sink.MouseMove(m.Dx, m.Dy);
                        break;
                    }
                    case MessageType.MouseButton:
                    {
                        var b = Frames.ReadMouseButton(payload.Span);
                        _sink.MouseButton(b.Button, b.Down);
                        break;
                    }
                    case MessageType.MouseWheel:
                    {
                        var w = Frames.ReadMouseWheel(payload.Span);
                        _sink.MouseWheel(w.Delta, w.Horizontal);
                        break;
                    }
                    case MessageType.ReleaseAll:
                        _sink.ReleaseAll();
                        break;
                    case MessageType.Heartbeat:
                    {
                        uint seq = Frames.ReadUInt32(payload.Span);
                        var buf = new byte[16];
                        int n = Frames.WriteHeartbeatAck(buf, seq);
                        await SendLockedAsync(stream, buf.AsMemory(0, n), sessionCts.Token).ConfigureAwait(false);
                        break;
                    }
                    case MessageType.ControlState:
                        ControlStateChanged?.Invoke(Frames.ReadByte(payload.Span) != 0);
                        break;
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
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidDataException) { }
        catch (KvmProtocolException) { }
        finally
        {
            if (sessionStream != null && ReferenceEquals(_activeStream, sessionStream)) _activeStream = null;
            try { _files.Abort(); } catch { }
            try { _sink.ReleaseAll(); } catch { }
            if (sessionStarted)
            {
                Interlocked.Decrement(ref _clients);
                try { ClientDisconnected?.Invoke(clientName); } catch { }
            }
        }
    }

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private async Task SendLockedAsync(Stream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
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

    /// <summary>边缘穿越：1 = 台式机光标碰到返回边，通知笔记本切回。</summary>
    public async Task<bool> SendEdgeCrossAsync(byte direction, float ratio = -1f)
    {
        var stream = _activeStream;
        if (stream is null) return false;
        var frame = new byte[10];
        Frames.WriteEdgeCross(frame, direction, ratio);
        try
        {
            await SendLockedAsync(stream, frame, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把台式机上的文件发给笔记本。按 256KB 分块发送，块间可插入心跳等帧。</summary>
    public async Task<bool> SendFileAsync(string path)
    {
        var stream = _activeStream;
        if (stream is null) return false;
        FileInfo fi;
        try { fi = new FileInfo(path); } catch { return false; }
        if (!fi.Exists || fi.Length > FileReceiver.MaxFileSize) return false;

        await _fileSendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                FileReceiver.ChunkSize, useAsync: true);
            var head = new byte[Frames.HeaderSize + 2 + 512 + 8];
            int n = Frames.WriteFileBegin(head, fi.Name, fs.Length);
            await SendLockedAsync(stream, head.AsMemory(0, n), CancellationToken.None).ConfigureAwait(false);

            var buf = new byte[Frames.HeaderSize + FileReceiver.ChunkSize];
            int read;
            while ((read = await fs.ReadAsync(buf.AsMemory(Frames.HeaderSize, FileReceiver.ChunkSize)).ConfigureAwait(false)) > 0)
            {
                Frames.WriteFileChunkHeader(buf, read);
                await SendLockedAsync(stream, buf.AsMemory(0, Frames.HeaderSize + read), CancellationToken.None).ConfigureAwait(false);
            }

            var end = new byte[Frames.HeaderSize];
            Frames.WriteFileEnd(end);
            await SendLockedAsync(stream, end, CancellationToken.None).ConfigureAwait(false);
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

    /// <summary>把被控端剪贴板发给当前连接的笔记本。</summary>
    public async Task<bool> SendClipboardAsync(ClipboardContent content)
    {
        var stream = _activeStream;
        if (stream is null) return false;
        var body = content.EncodePayload();
        if (body.Length > Frames.MaxPayloadSize) return false;
        var frame = new byte[Frames.HeaderSize + body.Length];
        Frames.WriteHeader(frame, content.Format == ClipboardFormat.Text ? MessageType.ClipText : MessageType.ClipImage, body.Length);
        Buffer.BlockCopy(body, 0, frame, Frames.HeaderSize, body.Length);
        try
        {
            await SendLockedAsync(stream, frame, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        if (_acceptTask is not null) { try { await _acceptTask.ConfigureAwait(false); } catch { } }
        try { _sink.ReleaseAll(); } catch { }
        try { _cts.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
        try { _fileSendLock.Dispose(); } catch { }
        try { _files.Dispose(); } catch { }
    }
}
