using System.Buffers.Binary;
using Kvm.Core;

namespace Kvm.Tests;

public static class Tests
{
    // ---------------- 协议 ----------------

    public static Task Frame_Key_Roundtrip()
    {
        var buf = new byte[64];
        var e = new KeyEvent(Down: true, Extended: true, Vk: 0x2E, Scan: 0x53);
        int n = Frames.WriteKey(buf, e);
        Check.Equal(10, n, "Key 帧长度");
        Check.Equal(6, BinaryPrimitives.ReadInt32LittleEndian(buf), "长度字段 = 1 + 负载长度");
        Check.Equal((byte)MessageType.Key, buf[4], "类型字节");
        Check.Equal(e, Frames.ReadKey(buf.AsSpan(5, n - 5)), "Key 负载往返");
        return Task.CompletedTask;
    }

    public static Task Frame_Mouse_Roundtrips()
    {
        var buf = new byte[64];

        int n = Frames.WriteMouseMove(buf, -300, 45);
        Check.Equal(9, n, "MouseMove 帧长度");
        Check.Equal(new MouseMoveEvent(-300, 45), Frames.ReadMouseMove(buf.AsSpan(5, n - 5)), "MouseMove 往返");

        n = Frames.WriteMouseButton(buf, new MouseButtonEvent(MouseButtonId.X2, true));
        Check.Equal(7, n, "MouseButton 帧长度");
        Check.Equal(new MouseButtonEvent(MouseButtonId.X2, true), Frames.ReadMouseButton(buf.AsSpan(5, n - 5)), "MouseButton 往返");

        n = Frames.WriteMouseWheel(buf, new MouseWheelEvent(-120, true));
        Check.Equal(8, n, "MouseWheel 帧长度");
        Check.Equal(new MouseWheelEvent(-120, true), Frames.ReadMouseWheel(buf.AsSpan(5, n - 5)), "MouseWheel 往返");

        n = Frames.WriteHeartbeat(buf, 0xDEADBEEF);
        Check.Equal(9, n, "Heartbeat 帧长度");
        Check.Equal(0xDEADBEEFu, Frames.ReadUInt32(buf.AsSpan(5, n - 5)), "Heartbeat 往返");

        n = Frames.WriteHeartbeatAck(buf, 7);
        Check.Equal((byte)MessageType.HeartbeatAck, buf[4], "Ack 类型");
        Check.Equal(7u, Frames.ReadUInt32(buf.AsSpan(5, n - 5)), "Ack 往返");

        n = Frames.WriteControlState(buf, true);
        Check.Equal(6, n, "ControlState 帧长度");
        Check.Equal((byte)1, Frames.ReadByte(buf.AsSpan(5, n - 5)), "ControlState 往返");

        n = Frames.WriteReleaseAll(buf);
        Check.Equal(5, n, "ReleaseAll 帧长度");
        Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(buf), "ReleaseAll 长度字段只含类型字节");
        return Task.CompletedTask;
    }

    public static Task Frame_Malformed_Throws()
    {
        bool threw = false;
        try { Frames.ReadKey(ReadOnlySpan<byte>.Empty); }
        catch (InvalidDataException) { threw = true; }
        Check.True(threw, "空负载应抛 InvalidDataException");

        threw = false;
        try { Frames.ReadMouseButton(new byte[] { 9, 1 }); }
        catch (InvalidDataException) { threw = true; }
        Check.True(threw, "未知鼠标键应抛 InvalidDataException");
        return Task.CompletedTask;
    }

    public static Task Control_Message_Roundtrip()
    {
        var nonce = Handshake.RandomBytes(16);
        var frame = new MessageBuilder().Byte(Handshake.ProtocolVersion).String("笔记本-01").Bytes(nonce).Build(MessageType.Hello);
        Check.Equal((byte)MessageType.Hello, frame[4], "Hello 类型");
        var hello = MessageParser.ParseHello(frame.AsMemory(5));
        Check.Equal(Handshake.ProtocolVersion, hello.Version, "版本");
        Check.Equal("笔记本-01", hello.ClientName, "UTF8 名称");
        Check.True(hello.Nonce.SequenceEqual(nonce), "nonce 往返");

        var salt = Handshake.RandomBytes(16);
        var frame2 = new MessageBuilder().String("DESKTOP").Bytes(salt).Bytes(nonce).Build(MessageType.PairRequired);
        var pr = MessageParser.ParsePairRequired(frame2.AsMemory(5));
        Check.Equal("DESKTOP", pr.ServerName, "服务端名");
        Check.True(pr.Salt.SequenceEqual(salt), "salt 往返");
        Check.True(pr.Nonce.SequenceEqual(nonce), "nonce2 往返");

        var frame3 = new MessageBuilder().String("DESKTOP").Bytes(nonce).Build(MessageType.Challenge);
        var ch = MessageParser.ParseChallenge(frame3.AsMemory(5));
        Check.Equal("DESKTOP", ch.ServerName, "Challenge 名");
        return Task.CompletedTask;
    }

    // ---------------- 热键 ----------------

    public static Task Hotkey_Parse_And_Format()
    {
        Check.True(HotkeyDef.TryParse("Ctrl+Alt+F12", out var d), "解析 Ctrl+Alt+F12");
        Check.Equal(new HotkeyDef(true, true, false, false, 0x7B), d, "解析结果");
        Check.Equal("Ctrl+Alt+F12", d.ToString(), "格式化");

        Check.True(HotkeyDef.TryParse("ctrl + shift + q", out var d2), "大小写和空格容错");
        Check.Equal(new HotkeyDef(true, false, true, false, (uint)'Q'), d2, "解析结果2");
        Check.Equal("Ctrl+Shift+Q", d2.ToString(), "格式化2");

        Check.True(HotkeyDef.TryParse("Win+Alt+ScrollLock", out var d3), "命名键");
        Check.Equal("Alt+Win+SCROLLLOCK", d3.ToString(), "修饰键输出顺序");
        return Task.CompletedTask;
    }

    public static Task Hotkey_Rejects_Invalid()
    {
        string[] bad = { "", "F12", "Ctrl", "Ctrl+Alt", "Ctrl+Alt+A+B", "Ctrl+Alt+NoSuchKey", "Ctrl+Alt+F99" };
        foreach (var s in bad)
        {
            Check.True(!HotkeyDef.TryParse(s, out _), $"应拒绝非法热键: '{s}'");
        }
        return Task.CompletedTask;
    }

    public static Task Hotkey_Machine_Triggers_And_Swallows()
    {
        var sm = new HotkeyStateMachine(new HotkeyDef(true, true, false, false, 0x7B));
        const uint LCtrl = 0xA2, LAlt = 0xA4, F12 = 0x7B;

        Check.True(!sm.Process(LCtrl, true, out _), "Ctrl 按下应放行");
        Check.True(!sm.Process(LAlt, true, out _), "Alt 按下应放行");

        bool handled = sm.Process(F12, true, out bool toggled);
        Check.True(handled && toggled, "组合键按下应吞掉并触发");

        handled = sm.Process(F12, true, out toggled);
        Check.True(handled && !toggled, "按住重复应吞掉但不重复触发");

        handled = sm.Process(F12, false, out toggled);
        Check.True(handled && !toggled, "抬起应吞掉");

        sm.Process(LCtrl, false, out _);
        sm.Process(LAlt, false, out _);
        sm.Process(LCtrl, true, out _);
        sm.Process(LAlt, true, out _);
        handled = sm.Process(F12, true, out toggled);
        Check.True(handled && toggled, "释放后再次按下应再次触发");
        return Task.CompletedTask;
    }

    public static Task Hotkey_Machine_Requires_Exact_Modifiers()
    {
        var sm = new HotkeyStateMachine(new HotkeyDef(true, true, false, false, 0x7B));
        const uint LCtrl = 0xA2, LAlt = 0xA4, LShift = 0xA0, F12 = 0x7B;

        sm.Process(LCtrl, true, out _);
        Check.True(!sm.Process(F12, true, out bool t1) && !t1, "缺 Alt 不应触发，F12 应放行");
        sm.Process(F12, false, out _);
        sm.Process(LAlt, false, out _);
        sm.Process(LCtrl, false, out _);

        sm.Process(LCtrl, true, out _);
        sm.Process(LAlt, true, out _);
        sm.Process(LShift, true, out _);
        Check.True(!sm.Process(F12, true, out bool t2) && !t2, "多按了 Shift 不应触发");
        sm.Process(F12, false, out _);

        // 未消费的按下，对应抬起必须放行，否则本地会丢键
        sm.Process(LShift, false, out _);
        Check.True(!sm.Process(F12, false, out _), "未消费的抬起应放行");
        return Task.CompletedTask;
    }

    public static Task Hotkey_Machine_KeyUp_After_Modifiers_Released()
    {
        var sm = new HotkeyStateMachine(new HotkeyDef(true, true, false, false, 0x7B));
        const uint LCtrl = 0xA2, LAlt = 0xA4, F12 = 0x7B;

        sm.Process(LCtrl, true, out _);
        sm.Process(LAlt, true, out _);
        Check.True(sm.Process(F12, true, out bool toggled) && toggled, "触发");

        // 先松修饰键再松主键：主键抬起仍应被吞掉
        sm.Process(LCtrl, false, out _);
        sm.Process(LAlt, false, out _);
        Check.True(sm.Process(F12, false, out _), "已消费按下的抬起应吞掉");

        // 之后正常按 F12 应放行
        Check.True(!sm.Process(F12, true, out bool t2) && !t2, "无修饰键时 F12 应放行");
        return Task.CompletedTask;
    }

    public static Task PressedState_Drains_Releases()
    {
        var ps = new PressedState();
        ps.Key(new KeyEvent(true, false, 0x41, 0x1E));
        ps.Key(new KeyEvent(true, true, 0x2E, 0x53));
        ps.Key(new KeyEvent(false, false, 0x41, 0x1E));
        ps.Button(MouseButtonId.Left, true);
        ps.Button(MouseButtonId.X1, true);
        ps.Button(MouseButtonId.Left, false);

        Check.Equal(1, ps.KeyCount, "剩余按下键数");
        Check.Equal(1, ps.Count - ps.KeyCount, "剩余按下鼠标键数");

        var keys = ps.DrainReleasedKeys();
        Check.Equal(1, keys.Count, "抬起键数");
        Check.Equal(new KeyEvent(false, true, 0x2E, 0x53), keys[0], "抬起事件保留扫描码和扩展位");

        var buttons = ps.DrainReleasedButtons();
        Check.Equal(1, buttons.Count, "抬起鼠标键数");
        Check.Equal(new MouseButtonEvent(MouseButtonId.X1, false), buttons[0], "X1 抬起");

        Check.Equal(0, ps.Count, "清空后计数");
        return Task.CompletedTask;
    }

    // ---------------- 地址解析 ----------------

    public static Task Address_Tolerant_Input()
    {
        const int def = 45871;

        Check.True(AddressParser.TryParse("192.168.1.74", def, out var h1, out var p1), "纯 IP");
        Check.Equal("192.168.1.74", h1, "纯 IP 主机");
        Check.Equal(def, p1, "纯 IP 默认端口");

        Check.True(AddressParser.TryParse("192.168.1.74:45871", def, out var h2, out var p2), "IP:端口");
        Check.Equal("192.168.1.74", h2, "IP:端口 主机");
        Check.Equal(45871, p2, "IP:端口 端口");

        Check.True(AddressParser.TryParse("  192.168.1.74  ", def, out var h3, out _), "前后空格");
        Check.Equal("192.168.1.74", h3, "前后空格 主机");

        // 中文输入法常见产物：全角数字、中文句号、全角冒号
        Check.True(AddressParser.TryParse("１９２。１６８。１。７４", def, out var h4, out _), "全角数字 + 中文句号");
        Check.Equal("192.168.1.74", h4, "全角归一化");

        Check.True(AddressParser.TryParse("192.168.1.74：45871", def, out var h5, out var p5), "全角冒号");
        Check.Equal("192.168.1.74", h5, "全角冒号 主机");
        Check.Equal(45871, p5, "全角冒号 端口");

        Check.True(AddressParser.TryParse("192.168.1.74： 45871", def, out _, out var p6), "全角冒号后带空格");
        Check.Equal(45871, p6, "全角冒号后带空格 端口");

        Check.True(AddressParser.TryParse("192.168.1.74 : 45871", def, out var h7, out var p7), "冒号两侧空格");
        Check.Equal("192.168.1.74", h7, "冒号两侧空格 主机");
        Check.Equal(45871, p7, "冒号两侧空格 端口");

        Check.True(AddressParser.TryParse("192,168,1,74", def, out var h8, out _), "逗号当点");
        Check.Equal("192.168.1.74", h8, "逗号归一化");

        Check.True(AddressParser.TryParse("http://192.168.1.74:45871/", def, out var h9, out var p9), "带 http 前缀和斜杠");
        Check.Equal("192.168.1.74", h9, "去前缀 主机");
        Check.Equal(45871, p9, "去前缀 端口");

        Check.True(AddressParser.TryParse("192.168.1.74 45871", def, out var h10, out var p10), "空格分隔端口");
        Check.Equal("192.168.1.74", h10, "空格分隔 主机");
        Check.Equal(45871, p10, "空格分隔 端口");

        Check.True(AddressParser.TryParse("DESKTOP-ABC", def, out var h11, out var p11), "主机名");
        Check.Equal("DESKTOP-ABC", h11, "主机名 主机");
        Check.Equal(def, p11, "主机名 默认端口");

        Check.True(AddressParser.TryParse("192.168.1.74\u200B", def, out var h12, out _), "零宽字符");
        Check.Equal("192.168.1.74", h12, "零宽字符被丢弃");
        return Task.CompletedTask;
    }

    public static Task Address_Rejects_Invalid()
    {
        const int def = 45871;
        string?[] bad =
        {
            null, "", "   ", "729058", "192.168.1", "192.168.1.74:abc", "192.168.1.74:70000",
            "192.168.1.74:0", "192.168.1.74 45871 99", "IP是192.168.1.74", "192.168.1.74:45871:1",
            "http://", "我的电脑",
        };
        foreach (var s in bad)
        {
            Check.True(!AddressParser.TryParse(s, def, out _, out _), $"应拒绝非法地址: '{s}'");
        }
        return Task.CompletedTask;
    }

    // ---------------- 握手 ----------------

    public static Task Handshake_Derive_And_Verify()
    {
        var salt = Handshake.RandomBytes(16);
        var k1 = Handshake.DeriveKeyFromPin("123456", salt);
        var k2 = Handshake.DeriveKeyFromPin("123456", salt);
        var k3 = Handshake.DeriveKeyFromPin("654321", salt);
        Check.Equal(32, k1.Length, "密钥长度");
        Check.True(k1.SequenceEqual(k2), "同 PIN 同盐应派生相同密钥");
        Check.True(!k1.SequenceEqual(k3), "不同 PIN 应派生不同密钥");

        var a = Handshake.RandomBytes(16);
        var b = Handshake.RandomBytes(16);
        var proof = Handshake.ComputeProof(k1, Handshake.LabelAuth, a, b);
        Check.Equal(32, proof.Length, "证明长度");
        Check.True(Handshake.VerifyProof(k2, Handshake.LabelAuth, a, b, proof), "正确证明应通过");
        Check.True(!Handshake.VerifyProof(k2, Handshake.LabelOk, a, b, proof), "标签不同应失败");
        Check.True(!Handshake.VerifyProof(k3, Handshake.LabelAuth, a, b, proof), "密钥不同应失败");
        Check.True(!Handshake.VerifyProof(k2, Handshake.LabelAuth, b, a, proof), "nonce 顺序不同应失败");

        var pin = Handshake.GeneratePin();
        Check.Equal(6, pin.Length, "PIN 长度");
        Check.True(pin.All(char.IsDigit), "PIN 应全为数字");
        return Task.CompletedTask;
    }

    // ---------------- 发现 ----------------

    public static Task Discovery_Response_Roundtrip()
    {
        var resp = DiscoveryProtocol.BuildResponse("DESKTOP-ABC", 45871, true);
        Check.True(DiscoveryProtocol.TryParseResponse(resp, "192.168.1.20", out var info), "解析响应");
        Check.Equal("DESKTOP-ABC", info.Name, "名称");
        Check.Equal("192.168.1.20", info.Address, "地址");
        Check.Equal(45871, info.TcpPort, "端口");
        Check.True(info.Paired, "已配对标志");

        Check.True(!DiscoveryProtocol.TryParseResponse(new byte[] { 1, 2, 3 }, "x", out _), "垃圾数据应拒绝");
        return Task.CompletedTask;
    }

    public static async Task Discovery_Loopback_Finds_Responder()
    {
        int udpPort = Net.FreeUdpPort();
        int tcpPort = Net.FreeTcpPort();
        using var responder = new DiscoveryResponder(udpPort, "DESKTOP-DISC", tcpPort, () => false);
        responder.Start();

        var found = await DiscoveryClient.DiscoverAsync(udpPort, TimeSpan.FromMilliseconds(800));
        var hit = found.FirstOrDefault(d => d.Name == "DESKTOP-DISC");
        Check.True(hit != null, "应能发现回环上的被控端");
        Check.Equal(tcpPort, hit!.TcpPort, "发现到的 TCP 端口");
        Check.True(!hit.Paired, "未配对标志");
    }

    // ---------------- 回环集成 ----------------

    private sealed class ServerFixture : IAsyncDisposable
    {
        public ConfigStore Store = null!;
        public KvmConfig Cfg = null!;
        public RecordingSink Sink = null!;
        public DesktopServer Server = null!;

        public static ServerFixture Create(string? receiveDirectory = null)
        {
            var store = new ConfigStore(Path.Combine(Path.GetTempPath(), "kvmtest-" + Guid.NewGuid().ToString("N")));
            var cfg = new KvmConfig { Role = "desktop", TcpPort = Net.FreeTcpPort(), MachineName = "DESKTOP-TEST" };
            var sink = new RecordingSink();
            var server = new DesktopServer(cfg, sink, () => store.Save(cfg), receiveDirectory);
            server.Start();
            return new ServerFixture { Store = store, Cfg = cfg, Sink = sink, Server = server };
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            try { Directory.Delete(Store.Directory, true); } catch { }
        }
    }

    public static async Task Integration_Pair_Send_And_ReleaseOnDisconnect()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();

        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);
        Check.True(res.NewlyPaired, "首次连接应走配对");
        Check.Equal("DESKTOP-TEST", res.PeerName, "对端名称");
        Check.True(f.Server.IsPaired, "服务端应保存密钥");
        Check.True(res.Key.SequenceEqual(f.Cfg.PairKey!), "两端密钥应一致");
        Check.True(File.Exists(f.Store.FilePath), "配对后配置应落盘");
        Check.Equal(f.Server.TcpPort, f.Cfg.TcpPort, "端口一致");

        var sender = new InputSender(res.Client);
        sender.EnqueueKey(new KeyEvent(true, false, 0x41, 0x1E));
        sender.EnqueueMove(10, -5);
        sender.EnqueueButton(new MouseButtonEvent(MouseButtonId.Left, true));
        sender.EnqueueWheel(new MouseWheelEvent(120, false));

        await Check.WaitUntil(() => f.Sink.Count >= 4, "事件送达");
        var e = f.Sink.Snapshot();
        Check.Equal(new KeyEvent(true, false, 0x41, 0x1E), (KeyEvent)e[0], "键按下");
        Check.Equal(new MouseMoveEvent(10, -5), (MouseMoveEvent)e[1], "位移");
        Check.Equal(new MouseButtonEvent(MouseButtonId.Left, true), (MouseButtonEvent)e[2], "左键按下");
        Check.Equal(new MouseWheelEvent(120, false), (MouseWheelEvent)e[3], "滚轮");

        sender.Dispose();
        await res.Client.DisposeAsync();
        await Check.WaitUntil(() => f.Sink.Snapshot().Contains("ReleaseAll"), "断开后应补发 ReleaseAll");
        await Check.WaitUntil(() => !f.Server.HasClient, "服务端会话应结束");
    }

    public static async Task Integration_Reconnect_With_StoredKey()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);
        await res.Client.DisposeAsync();

        var res2 = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", res.Key, null, CancellationToken.None);
        Check.True(!res2.NewlyPaired, "复用密钥不应再配对");
        Check.Equal("DESKTOP-TEST", res2.PeerName, "重连对端名称");
        await res2.Client.DisposeAsync();
    }

    public static async Task Integration_WrongPin_Is_Rejected()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        string wrong = pin == "000000" ? "111111" : "000000";
        await Check.ThrowsAsync<PairingFailedException>(
            () => KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, wrong, CancellationToken.None),
            "错误配对码应被拒绝");
        Check.True(!f.Server.IsPaired, "失败后不应处于已配对状态");
    }

    public static async Task Integration_WrongKey_Is_Rejected()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);
        await res.Client.DisposeAsync();

        var bogus = Handshake.RandomBytes(32);
        await Check.ThrowsAsync<AuthenticationFailedException>(
            () => KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", bogus, null, CancellationToken.None),
            "错误密钥应被拒绝");
    }

    public static async Task Integration_Pin_Invalidated_After_Three_Failures()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        string wrong = pin == "000000" ? "111111" : "000000";

        for (int i = 0; i < 3; i++)
        {
            await Check.ThrowsAsync<PairingFailedException>(
                () => KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, wrong, CancellationToken.None),
                $"第 {i + 1} 次错误配对码应被拒绝");
        }

        await Check.ThrowsAsync<PairingFailedException>(
            () => KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None),
            "连续失败 3 次后旧配对码应失效");
    }

    public static async Task Integration_Heartbeat_Keeps_Session_Alive()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);

        await Task.Delay(2600);
        Check.True(res.Client.IsConnected, "心跳正常时客户端应保持连接");
        Check.True(f.Server.HasClient, "心跳正常时服务端应保持会话");

        await res.Client.DisposeAsync();
        await Check.WaitUntil(() => !f.Server.HasClient, "断开后服务端应清理会话");
    }

    public static async Task Sender_Coalesces_Moves_And_Preserves_Order()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);

        var sender = new InputSender(res.Client);
        const int moveCount = 500;
        for (int i = 0; i < moveCount; i++) sender.EnqueueMove(2, 1);
        sender.EnqueueKey(new KeyEvent(true, false, 0x42, 0x30));

        await Check.WaitUntil(() => f.Sink.Snapshot().Any(x => x is KeyEvent), "按键送达");
        var entries = f.Sink.Snapshot();
        int keyIndex = entries.FindIndex(x => x is KeyEvent);
        Check.True(keyIndex >= 1, "按键之前应有位移帧");

        int sumX = 0, sumY = 0;
        for (int i = 0; i < keyIndex; i++)
        {
            var m = (MouseMoveEvent)entries[i];
            sumX += m.Dx;
            sumY += m.Dy;
        }
        Check.Equal(moveCount * 2, sumX, "X 位移总量不变");
        Check.Equal(moveCount, sumY, "Y 位移总量不变");
        Check.True(keyIndex < moveCount, $"连续位移应被合并（实际发出 {keyIndex} 帧）");
        Check.Equal(0L, sender.DroppedCount, "不应丢事件");

        sender.Dispose();
        await res.Client.DisposeAsync();
    }

    // ---------------- 剪贴板同步 ----------------

    public static Task Clipboard_Payload_Roundtrip()
    {
        const string text = "你好，剪贴板！\nline2\t🙂";
        var t = ClipboardContent.FromText(text);
        Check.Equal(ClipboardFormat.Text, t.Format, "文本格式");
        var tBytes = t.EncodePayload();
        Check.Equal(t.PayloadLength, tBytes.Length, "文本 PayloadLength 与实际字节数一致");
        var tBack = ClipboardContent.FromPayload(ClipboardFormat.Text, tBytes);
        Check.True(tBack is not null && tBack.Text == text, "文本往返一致");

        var img = new byte[512];
        for (int i = 0; i < img.Length; i++) img[i] = (byte)(i * 7);
        var c = ClipboardContent.FromImage(img);
        Check.Equal(img.Length, c.PayloadLength, "图片长度");
        var cBack = ClipboardContent.FromPayload(ClipboardFormat.Image, c.EncodePayload());
        Check.True(cBack is not null && cBack.Data!.SequenceEqual(img), "图片往返一致");

        Check.True(ClipboardContent.FromPayload(ClipboardFormat.Image, Array.Empty<byte>()) is null, "空图片应返回 null");
        return Task.CompletedTask;
    }

    public static async Task Integration_Clipboard_Both_Directions()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);

        var serverGot = new List<(ClipboardFormat Format, byte[] Payload)>();
        f.Server.ClipboardReceived += (format, payload) => { lock (serverGot) serverGot.Add((format, payload)); };
        var clientGot = new List<(ClipboardFormat Format, byte[] Payload)>();
        res.Client.ClipboardReceived += (format, payload) => { lock (clientGot) clientGot.Add((format, payload)); };

        // 笔记本 → 台式机：文本
        Check.True(await res.Client.SendClipboardAsync(ClipboardContent.FromText("从笔记本复制的文本")), "发送文本成功");
        await Check.WaitUntil(() => { lock (serverGot) return serverGot.Count >= 1; }, "服务端收到文本");
        (ClipboardFormat Format, byte[] Payload) first;
        lock (serverGot) first = serverGot[0];
        Check.Equal(ClipboardFormat.Text, first.Format, "服务端收到的是文本");
        Check.Equal("从笔记本复制的文本", ClipboardContent.FromPayload(first.Format, first.Payload)!.Text, "服务端文本内容一致");

        // 台式机 → 笔记本：较大的图片（超过旧 1MB 上限，验证大帧与缓冲区增长）
        var big = new byte[3 * 1024 * 1024];
        new Random(1234).NextBytes(big);
        Check.True(await f.Server.SendClipboardAsync(ClipboardContent.FromImage(big)), "服务端发送大图片成功");
        await Check.WaitUntil(() => { lock (clientGot) return clientGot.Count >= 1; }, "笔记本收到图片");
        (ClipboardFormat Format, byte[] Payload) second;
        lock (clientGot) second = clientGot[0];
        Check.Equal(ClipboardFormat.Image, second.Format, "笔记本收到的是图片");
        Check.True(second.Payload.SequenceEqual(big), "笔记本收到的图片字节一致");

        // 连接保持正常
        Check.True(res.Client.IsConnected && f.Server.HasClient, "大帧传输后连接仍正常");

        await res.Client.DisposeAsync();
        await Check.WaitUntil(() => !f.Server.HasClient, "断开后服务端清理会话");
    }

    // ---------------- 屏幕边缘穿越 ----------------

    public static Task ScreenEdges_Parse_And_Detect()
    {
        Check.True(ScreenEdges.TryParse("top", out var e1) && e1 == ScreenEdge.Top, "解析 top");
        Check.True(ScreenEdges.TryParse("BOTTOM", out var e2) && e2 == ScreenEdge.Bottom, "解析大小写不敏感");
        Check.True(ScreenEdges.TryParse(" left ", out var e3) && e3 == ScreenEdge.Left, "解析带空格");
        Check.True(ScreenEdges.ParseOrNull("right") == ScreenEdge.Right, "ParseOrNull right");
        Check.True(ScreenEdges.ParseOrNull("nope") is null, "非法边缘返回 null");
        Check.True(ScreenEdges.ParseOrNull(null) is null, "null 返回 null");
        Check.True(ScreenEdges.ParseOrNull("  ") is null, "空白返回 null");
        Check.Equal("bottom", ScreenEdges.ToName(ScreenEdge.Bottom), "ToName");

        const int w = 1920, h = 1080;
        Check.True(ScreenEdges.IsAtEdge(ScreenEdge.Top, 500, 0, w, h), "y=0 在顶边");
        Check.True(!ScreenEdges.IsAtEdge(ScreenEdge.Top, 500, 1, w, h), "y=1 不在顶边");
        Check.True(ScreenEdges.IsAtEdge(ScreenEdge.Bottom, 500, h - 1, w, h), "底边");
        Check.True(!ScreenEdges.IsAtEdge(ScreenEdge.Bottom, 500, h - 2, w, h), "底边内侧不触发");
        Check.True(ScreenEdges.IsAtEdge(ScreenEdge.Left, 0, 500, w, h), "左边");
        Check.True(ScreenEdges.IsAtEdge(ScreenEdge.Right, w - 1, 500, w, h), "右边");
        Check.True(!ScreenEdges.IsAtEdge(ScreenEdge.Top, 500, 0, 0, 0), "尺寸为 0 时不触发");

        Check.Equal((960, 6), ScreenEdges.InsetPoint(ScreenEdge.Top, w, h), "顶边落点向内缩进");
        Check.Equal((960, h - 1 - 6), ScreenEdges.InsetPoint(ScreenEdge.Bottom, w, h), "底边落点向内缩进");
        Check.Equal((6, 540), ScreenEdges.InsetPoint(ScreenEdge.Left, w, h), "左边落点向内缩进");
        Check.Equal((w - 1 - 6, 540), ScreenEdges.InsetPoint(ScreenEdge.Right, w, h), "右边落点向内缩进");
        Check.True(!ScreenEdges.IsAtEdge(ScreenEdge.Top, 960, ScreenEdges.InsetPoint(ScreenEdge.Top, w, h).Y, w, h), "落点不在边上");
        return Task.CompletedTask;
    }

    /// <summary>等比例穿越：笔记本光标在左边（x 比例小）→ 台式机光标也落在底边靠左；居中、贴边、越界都要夹住。</summary>
    public static Task ScreenEdges_Proportional_Placement()
    {
        const int lw = 2560;              // 笔记本宽度
        const int dw = 3840, dh = 2160;   // 台式机

        // 笔记本光标在 x=0（最左）→ 比例 0 → 台式机底边 x=0
        float ratioLeft = 0f / (lw - 1);
        var (x, y) = ScreenEdges.InsetPointAt(ScreenEdge.Bottom, dw, dh, ratioLeft, 100);
        Check.Equal(0, x, "比例 0 → 台式机底边最左");
        Check.Equal(dh - 1 - 100, y, "底边落点向内缩进 100");

        // 笔记本光标在 x=640（左侧 25%）→ 台式机 x ≈ 0.25 × 3839
        float ratioQuarter = 640f / (lw - 1);
        var p2 = ScreenEdges.InsetPointAt(ScreenEdge.Bottom, dw, dh, ratioQuarter, 100);
        Check.True(Math.Abs(p2.X - 960) <= 1, $"比例 0.25 → 台式机 x≈960（实际 {p2.X}）");
        Check.True(p2.X < dw / 2, "笔记本在左边时台式机也在左边");

        // 笔记本光标在 x=2560（最右）→ 台式机最右
        var p3 = ScreenEdges.InsetPointAt(ScreenEdge.Bottom, dw, dh, 1f, 100);
        Check.Equal(dw - 1, p3.X, "比例 1 → 台式机底边最右");

        // 比例缺省（-1）→ 边中点（保持旧行为）
        var p4 = ScreenEdges.InsetPointAt(ScreenEdge.Bottom, dw, dh, -1f, 100);
        Check.Equal(dw / 2, p4.X, "未指定比例时取中点");

        // 越界比例夹到 0..1；左右边时按纵向比例取 y
        var p5 = ScreenEdges.InsetPointAt(ScreenEdge.Right, dw, dh, 2.5f, 100);
        Check.Equal(dw - 1 - 100, p5.X, "右边落点向内缩进");
        Check.Equal(dh - 1, p5.Y, "越界比例夹到 1 → 最下端");
        var p6 = ScreenEdges.InsetPointAt(ScreenEdge.Left, dw, dh, 0.5f, 100);
        Check.Equal(100, p6.X, "左边落点向内缩进");
        Check.Equal(dh / 2, p6.Y, "左边纵向比例 0.5 → 中点");
        return Task.CompletedTask;
    }

    // ---------------- 触控板手势引擎 ----------------

    private static Dictionary<uint, TouchpadPoint> Contacts(params (uint Id, float X, float Y)[] pts)
    {
        var d = new Dictionary<uint, TouchpadPoint>();
        foreach (var p in pts) d[p.Id] = new TouchpadPoint(p.X, p.Y);
        return d;
    }

    public static Task Touchpad_TwoFinger_Scroll_Direction()
    {
        static int RunScroll(bool natural, float totalDy)
        {
            var eng = new TouchpadGestureEngine(1.0, 1.0, natural);
            long now = 1000;
            int total = 0;
            const int steps = 10;
            for (int i = 0; i <= steps; i++)
            {
                float y = 0.5f + totalDy * i / steps;
                now += 16;
                foreach (var g in eng.Update(Contacts((1, 0.4f, y), (2, 0.6f, y)), now))
                    if (g is ScrollGesture s) total += s.WheelY;
            }
            now += 16;
            foreach (var g in eng.Update(Contacts(), now))
                if (g is ScrollGesture s) total += s.WheelY;
            return total;
        }

        int up = RunScroll(false, -0.15f); // 两指上滑
        Check.True(up > 0, $"传统方向：两指上滑应产生正滚轮（实际 {up}）");
        Check.True(up >= 240 && up <= 480, $"上滑 15% 触控板约 360 单位（实际 {up}）");

        int down = RunScroll(false, 0.15f);
        Check.True(down < 0, $"传统方向：两指下滑应产生负滚轮（实际 {down}）");
        Check.True(Math.Abs(down + up) <= 120, "上下滑滚轮量应对称");

        int natural = RunScroll(true, -0.15f);
        Check.True(natural < 0, $"自然滚动：两指上滑应产生负滚轮（实际 {natural}）");
        Check.True(Math.Abs(natural + up) <= 120, "自然滚动与传统方向大小相同、方向相反");
        return Task.CompletedTask;
    }

    public static Task Touchpad_Pinch_Zoom()
    {
        var eng = new TouchpadGestureEngine(1.0, 1.0, false);
        long now = 1000;
        int zoom = 0;
        bool scrollSeen = false;
        for (int i = 0; i <= 20; i++)
        {
            float half = 0.1f + 0.15f * i / 20f; // 间距 0.2 → 0.5
            now += 16;
            foreach (var g in eng.Update(Contacts((1, 0.5f - half, 0.5f), (2, 0.5f + half, 0.5f)), now))
            {
                if (g is ZoomGesture z) zoom += z.WheelDelta;
                if (g is ScrollGesture) scrollSeen = true;
            }
        }
        now += 16;
        foreach (var g in eng.Update(Contacts(), now))
            if (g is ZoomGesture z) zoom += z.WheelDelta;

        Check.True(zoom > 0, $"双指张开放大应产生正缩放滚轮（实际 {zoom}）");
        Check.True(!scrollSeen, "缩放过程中不应同时产生滚动");
        return Task.CompletedTask;
    }

    /// <summary>两指并排上下滑、但两指前后错开（错位 7%）时，不能把错位当成捏合 → 不能出现 Ctrl+滚轮缩放。</summary>
    public static Task Touchpad_Vertical_Swipe_Stagger_Does_Not_Zoom()
    {
        var eng = new TouchpadGestureEngine(1.0, 1.0, false);
        long now = 1000;
        int scroll = 0;
        var zooms = new List<int>();
        const int steps = 16;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float y = 0.65f - 0.25f * t;   // 两指一起向上滑 25% 触控板
            float stagger = 0.07f * t;     // 后一根手指越落越靠下
            now += 16;
            foreach (var g in eng.Update(Contacts((1, 0.44f, y), (2, 0.56f, y + stagger)), now))
            {
                if (g is ScrollGesture s) scroll += s.WheelY;
                else if (g is ZoomGesture z) zooms.Add(z.WheelDelta);
            }
        }
        now += 16;
        foreach (var g in eng.Update(Contacts(), now))
        {
            if (g is ScrollGesture s) scroll += s.WheelY;
            else if (g is ZoomGesture z) zooms.Add(z.WheelDelta);
        }

        Check.True(zooms.Count == 0, $"两指错位上下滑不应触发缩放（实际 {zooms.Count} 次）");
        Check.True(scroll > 0, $"两指错位上下滑仍应正常滚动（实际滚轮 {scroll}）");
        return Task.CompletedTask;
    }

    /// <summary>真的捏合（间距拉开、质心只有一点点漂移）仍应识别为缩放。</summary>
    public static Task Touchpad_Pinch_With_Slight_Drift_Still_Zooms()
    {
        var eng = new TouchpadGestureEngine(1.0, 1.0, false);
        long now = 1000;
        int zoom = 0;
        bool scrollSeen = false;
        const int steps = 20;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float half = 0.1f + 0.15f * t;  // 间距 0.2 → 0.5
            float drift = 0.02f * t;        // 两指整体轻微上漂 2%
            now += 16;
            foreach (var g in eng.Update(Contacts((1, 0.5f - half, 0.5f - drift), (2, 0.5f + half, 0.5f - drift)), now))
            {
                if (g is ZoomGesture z) zoom += z.WheelDelta;
                if (g is ScrollGesture) scrollSeen = true;
            }
        }
        now += 16;
        foreach (var g in eng.Update(Contacts(), now))
            if (g is ZoomGesture z) zoom += z.WheelDelta;

        Check.True(zoom > 0, $"带轻微漂移的张开仍应缩放（实际 {zoom}）");
        Check.True(!scrollSeen, "缩放过程中不应同时产生滚动");
        return Task.CompletedTask;
    }

    /// <summary>两指上下叠放（垂直分离轴）上下滑，同样不能误判为缩放。</summary>
    public static Task Touchpad_Stacked_Fingers_Swipe_Does_Not_Zoom()
    {
        var eng = new TouchpadGestureEngine(1.0, 1.0, false);
        long now = 1000;
        int scroll = 0;
        var zooms = new List<int>();
        const int steps = 16;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float y = 0.7f - 0.3f * t;
            // 上下叠放的两指：上面一根比下面一根多走一点点（垂直间距变化 4%）
            now += 16;
            foreach (var g in eng.Update(Contacts((1, 0.5f, y), (2, 0.5f, y + 0.14f + 0.04f * t)), now))
            {
                if (g is ScrollGesture s) scroll += s.WheelY;
                else if (g is ZoomGesture z) zooms.Add(z.WheelDelta);
            }
        }
        now += 16;
        foreach (var g in eng.Update(Contacts(), now))
        {
            if (g is ScrollGesture s) scroll += s.WheelY;
            else if (g is ZoomGesture z) zooms.Add(z.WheelDelta);
        }

        Check.True(zooms.Count == 0, $"上下叠放两指滑动不应触发缩放（实际 {zooms.Count} 次）");
        Check.True(scroll > 0, $"上下叠放两指滑动应正常滚动（实际滚轮 {scroll}）");
        return Task.CompletedTask;
    }

    public static Task Touchpad_Tap_And_ThreeFinger_Swipe()
    {
        // 双指轻触 → TapGesture(2)
        var eng = new TouchpadGestureEngine();
        long now = 1000;
        var all = new List<TouchpadGesture>();
        for (int i = 0; i < 4; i++)
        {
            now += 16;
            all.AddRange(eng.Update(Contacts((1, 0.4f, 0.5f), (2, 0.6f, 0.5f)), now));
        }
        now += 16;
        all.AddRange(eng.Update(Contacts(), now));
        Check.True(all.OfType<TapGesture>().Any(t => t.Fingers == 2), "双指轻触应识别为 TapGesture(2)");
        Check.True(!all.OfType<SwipeGesture>().Any(), "轻触不应识别成滑动");

        // 三指上滑 → SwipeGesture(Up)
        var up = RunThreeFingerSwipe(0f, -0.3f);
        Check.True(up.OfType<SwipeGesture>().Any(s => s.Direction == SwipeDirection.Up), "三指上滑应识别为 SwipeGesture(Up)");

        // 三指下滑 → SwipeGesture(Down)
        var down = RunThreeFingerSwipe(0f, 0.3f);
        Check.True(down.OfType<SwipeGesture>().Any(s => s.Direction == SwipeDirection.Down), "三指下滑应识别为 SwipeGesture(Down)");

        // 三指左滑 → SwipeGesture(Left)
        var left = RunThreeFingerSwipe(-0.3f, 0f);
        Check.True(left.OfType<SwipeGesture>().Any(s => s.Direction == SwipeDirection.Left), "三指左滑应识别为 SwipeGesture(Left)");

        // 三指右滑 → SwipeGesture(Right)
        var right = RunThreeFingerSwipe(0.3f, 0f);
        Check.True(right.OfType<SwipeGesture>().Any(s => s.Direction == SwipeDirection.Right), "三指右滑应识别为 SwipeGesture(Right)");
        return Task.CompletedTask;
    }

    private static List<TouchpadGesture> RunThreeFingerSwipe(float totalDx, float totalDy)
    {
        var eng = new TouchpadGestureEngine();
        long now = 1000;
        var all = new List<TouchpadGesture>();
        const int steps = 12;
        for (int i = 0; i <= steps; i++)
        {
            float dx = totalDx * i / steps;
            float dy = totalDy * i / steps;
            now += 30;
            all.AddRange(eng.Update(Contacts(
                (1, 0.3f + dx, 0.5f + dy),
                (2, 0.5f + dx, 0.5f + dy),
                (3, 0.7f + dx, 0.5f + dy)), now));
        }
        now += 30;
        all.AddRange(eng.Update(Contacts(), now));
        return all;
    }

    public static Task TouchpadActivity_Marks_Recent_Input()
    {
        TouchpadActivity.Clear();
        Check.True(!TouchpadActivity.IsRecent(), "清除后指针不活跃");
        Check.True(!TouchpadActivity.IsButtonRecent(), "清除后按键不活跃");

        TouchpadActivity.Mark();
        Check.True(TouchpadActivity.IsRecent(250), "标记后 250ms 内指针活跃");
        TouchpadActivity.MarkButton();
        Check.True(TouchpadActivity.IsButtonRecent(200), "标记后 200ms 内按键活跃");

        TouchpadActivity.Clear();
        Check.True(!TouchpadActivity.IsRecent() && !TouchpadActivity.IsButtonRecent(), "再次清除后均不活跃");
        return Task.CompletedTask;
    }

    /// <summary>老配置（没有 ConfigVersion、NaturalScroll=false）加载后应一次性迁移成自然滚动；之后用户手动改回传统方向要保留。</summary>
    public static Task Config_Migrates_To_Natural_Scroll()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kvm-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ConfigStore(dir);
            File.WriteAllText(store.FilePath, "{\"Role\":\"laptop\",\"TouchpadNaturalScroll\":false}");
            var cfg = store.Load();
            Check.True(cfg.TouchpadNaturalScroll, "老配置升级后应变成自然滚动");
            Check.True(cfg.ConfigVersion == ConfigStore.CurrentConfigVersion, "迁移后应写入新版本号");

            // 用户在菜单里手动关掉自然滚动（传统方向）并保存，重载后必须保持
            cfg.TouchpadNaturalScroll = false;
            store.Save(cfg);
            var again = store.Load();
            Check.True(!again.TouchpadNaturalScroll, "用户手动改回传统方向后不应被迁移覆盖");

            // 全新安装默认就是自然滚动
            var fresh = new ConfigStore(Path.Combine(dir, "fresh")).Load();
            Check.True(fresh.TouchpadNaturalScroll, "新装默认应为自然滚动（内容跟手）");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    // ---------------- 文件传输与边缘穿越帧 ----------------

    public static Task Frame_File_And_Edge_Roundtrip()
    {
        var buf = new byte[1024];
        int n = Frames.WriteFileBegin(buf, "报告 2026.pdf", 123456789L);
        Check.Equal((byte)MessageType.FileBegin, buf[4], "FileBegin 类型");
        Check.Equal(n - 4, BinaryPrimitives.ReadInt32LittleEndian(buf), "FileBegin 长度字段 = 1 + 负载");
        Frames.ReadFileBegin(buf.AsSpan(5, n - 5), out var name, out var size);
        Check.Equal("报告 2026.pdf", name, "文件名往返（UTF8 中文）");
        Check.Equal(123456789L, size, "文件大小往返");

        n = Frames.WriteFileChunkHeader(buf, 4096);
        Check.Equal(5 + 4096, n, "FileChunk 帧长 = 头 + 数据");
        Check.Equal(4097, BinaryPrimitives.ReadInt32LittleEndian(buf), "FileChunk 长度字段 = 1 + 数据长度");
        Check.Equal((byte)MessageType.FileChunk, buf[4], "FileChunk 类型");

        n = Frames.WriteFileEnd(buf);
        Check.Equal(5, n, "FileEnd 帧长");
        Check.Equal((byte)MessageType.FileEnd, buf[4], "FileEnd 类型");

        n = Frames.WriteEdgeCross(buf, 1);
        Check.Equal(10, n, "EdgeCross 帧长（1 字节方向 + 4 字节沿边比例）");
        Check.Equal((byte)MessageType.EdgeCross, buf[4], "EdgeCross 类型");
        var (edgeDir, edgeRatio) = Frames.ReadEdgeCrossEx(buf.AsSpan(5, n - 5));
        Check.Equal((byte)1, edgeDir, "EdgeCross 往返（方向）");
        Check.True(Math.Abs(edgeRatio + 1f) < 1e-6f, $"未指定比例时应为 -1（实际 {edgeRatio}）");

        n = Frames.WriteEdgeCross(buf, 0, 0.25f);
        var (dir2, ratio2) = Frames.ReadEdgeCrossEx(buf.AsSpan(5, n - 5));
        Check.Equal((byte)0, dir2, "EdgeCross 往返（带比例的方向）");
        Check.True(Math.Abs(ratio2 - 0.25f) < 1e-6f, $"沿边比例往返（实际 {ratio2}）");
        return Task.CompletedTask;
    }

    public static Task FileReceiver_Abort_And_Sanitize()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kvmrecv-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var r = new FileReceiver(dir))
            {
                r.Begin("a.bin", 100);
                r.Chunk(new byte[40]);
                Check.True(r.IsReceiving, "接收中");
                r.Abort();
                Check.True(!r.IsReceiving, "中止后不再接收");
                Check.True(!Directory.EnumerateFiles(dir).Any(), "中止后不留 .part 半成品");
            }

            using (var r = new FileReceiver(dir))
            {
                string? got = null;
                r.FileCompleted += p => got = p;
                r.Begin("../evil/名字?.txt", 10);
                r.Chunk(new byte[5]);
                r.End();
                Check.True(got is null, "字节数不足不应完成");
                Check.True(!Directory.EnumerateFiles(dir).Any(), "不完整文件应删除");
            }

            using (var r = new FileReceiver(dir))
            {
                string? got = null;
                r.FileCompleted += p => got = p;
                r.Begin("..\\..\\目录/合法名?.txt", 3);
                r.Chunk(new byte[] { 1, 2, 3 });
                r.End();
                Check.True(got != null && Path.GetFileName(got) == "合法名_.txt", "净化路径与非法字符");
                Check.Equal(3L, new FileInfo(got!).Length, "文件长度");
            }

            // 重名自动加 (1)
            using (var r = new FileReceiver(dir))
            {
                string? got = null;
                r.FileCompleted += p => got = p;
                r.Begin("合法名_.txt", 1);
                r.Chunk(new byte[] { 9 });
                r.End();
                Check.Equal("合法名_ (1).txt", Path.GetFileName(got), "重名自动加序号");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        return Task.CompletedTask;
    }

    public static async Task Integration_File_Transfer_Both_Directions()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kvmfiles-" + Guid.NewGuid().ToString("N"));
        string serverDir = Path.Combine(dir, "desktop");
        string clientDir = Path.Combine(dir, "laptop");
        Directory.CreateDirectory(dir);
        string src = Path.Combine(dir, "源文件.txt");
        var content = new byte[700 * 1024]; // 超过 2 个 256KB 分块
        new Random(42).NextBytes(content);
        await File.WriteAllBytesAsync(src, content);

        try
        {
            await using var f = ServerFixture.Create(serverDir);
            string pin = f.Server.EnsurePin();
            var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin,
                CancellationToken.None, clientDir);

            var serverGot = new List<string>();
            f.Server.FileReceived += p => { lock (serverGot) serverGot.Add(p); };
            var clientGot = new List<string>();
            res.Client.FileReceived += p => { lock (clientGot) clientGot.Add(p); };

            // 笔记本 → 台式机
            Check.True(await res.Client.SendFileAsync(src), "笔记本发送文件成功");
            await Check.WaitUntil(() => { lock (serverGot) return serverGot.Count >= 1; }, "台式机收到文件");
            string p1;
            lock (serverGot) p1 = serverGot[0];
            Check.Equal("源文件.txt", Path.GetFileName(p1), "文件名保留");
            Check.Equal(serverDir, Path.GetDirectoryName(p1), "保存到指定目录");
            Check.True((await File.ReadAllBytesAsync(p1)).SequenceEqual(content), "笔记本→台式机 内容一致");
            Check.True(!File.Exists(p1 + ".part"), "完成后不留 .part");

            // 同名再发一次 → 自动改名
            Check.True(await res.Client.SendFileAsync(src), "再次发送成功");
            await Check.WaitUntil(() => { lock (serverGot) return serverGot.Count >= 2; }, "台式机收到第二个文件");
            string p2;
            lock (serverGot) p2 = serverGot[1];
            Check.Equal("源文件 (1).txt", Path.GetFileName(p2), "重名自动加序号");

            // 台式机 → 笔记本
            Check.True(await f.Server.SendFileAsync(src), "台式机发送文件成功");
            await Check.WaitUntil(() => { lock (clientGot) return clientGot.Count >= 1; }, "笔记本收到文件");
            string p3;
            lock (clientGot) p3 = clientGot[0];
            Check.Equal("源文件.txt", Path.GetFileName(p3), "笔记本端文件名");
            Check.True((await File.ReadAllBytesAsync(p3)).SequenceEqual(content), "台式机→笔记本 内容一致");

            // 传输后连接仍可用：输入帧照常送达
            using (var sender = new InputSender(res.Client))
            {
                sender.EnqueueKey(new KeyEvent(true, false, 0x41, 0x1E));
                await Check.WaitUntil(() => f.Sink.Snapshot().Any(x => x is KeyEvent), "文件传输后输入帧仍送达");
            }

            await res.Client.DisposeAsync();
            await Check.WaitUntil(() => !f.Server.HasClient, "断开后服务端清理会话");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task Integration_EdgeCross_Both_Directions()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-TEST", null, pin, CancellationToken.None);

        var serverEdges = new List<(byte Dir, float Ratio)>();
        f.Server.EdgeCrossed += (d, r) => { lock (serverEdges) serverEdges.Add((d, r)); };
        var clientEdges = new List<(byte Dir, float Ratio)>();
        res.Client.EdgeCrossed += (d, r) => { lock (clientEdges) clientEdges.Add((d, r)); };

        using (var sender = new InputSender(res.Client))
        {
            sender.EnqueueEdgeCross(0, 0.25f);
            await Check.WaitUntil(() => { lock (serverEdges) return serverEdges.Count >= 1; }, "台式机收到 EdgeCross(0)");
        }
        lock (serverEdges)
        {
            Check.Equal((byte)0, serverEdges[0].Dir, "进入方向为 0");
            Check.True(Math.Abs(serverEdges[0].Ratio - 0.25f) < 1e-6f, $"沿边比例应传到台式机（实际 {serverEdges[0].Ratio}）");
        }

        Check.True(await f.Server.SendEdgeCrossAsync(1, 0.75f), "台式机发送 EdgeCross(1)（带沿边比例）");
        await Check.WaitUntil(() => { lock (clientEdges) return clientEdges.Count >= 1; }, "笔记本收到 EdgeCross(1)");
        lock (clientEdges)
        {
            Check.Equal((byte)1, clientEdges[0].Dir, "返回方向为 1");
            Check.True(Math.Abs(clientEdges[0].Ratio - 0.75f) < 1e-6f, $"返回时的沿边比例应传到笔记本（实际 {clientEdges[0].Ratio}）");
        }

        await res.Client.DisposeAsync();
        await Check.WaitUntil(() => !f.Server.HasClient, "断开后清理会话");
    }

    // ---------------- 配对确认 ----------------

    public static async Task Integration_Pairing_Confirmation()
    {
        await using var f = ServerFixture.Create();
        string pin = f.Server.EnsurePin();
        string? seenName = null, seenIp = null, seenPin = null;
        f.Server.ConfirmPairing = (name, ip, p) =>
        {
            seenName = name;
            seenIp = ip;
            seenPin = p;
            return false;
        };

        await Check.ThrowsAsync<PairingRejectedException>(
            () => KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-NEW", null, pin, CancellationToken.None),
            "被拒绝的配对请求应失败");
        Check.Equal("LAPTOP-NEW", seenName, "回调收到笔记本名称");
        Check.Equal("127.0.0.1", seenIp, "回调收到来源 IP");
        Check.Equal(pin, seenPin, "回调收到当前配对码");
        Check.True(!f.Server.IsPaired, "拒绝后不应配对");
        Check.True(f.Cfg.PairKey is null, "拒绝后不保存密钥");

        // 拒绝不应消耗配对码：改为允许后应能正常配对
        f.Server.ConfirmPairing = (_, _, _) => true;
        var res = await KvmClient.ConnectAsync("127.0.0.1", f.Cfg.TcpPort, "LAPTOP-NEW", null, pin, CancellationToken.None);
        Check.True(res.NewlyPaired, "允许后应配对成功");
        await res.Client.DisposeAsync();
        await Check.WaitUntil(() => !f.Server.HasClient, "断开后清理会话");
    }
}
