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

        public static ServerFixture Create()
        {
            var store = new ConfigStore(Path.Combine(Path.GetTempPath(), "kvmtest-" + Guid.NewGuid().ToString("N")));
            var cfg = new KvmConfig { Role = "desktop", TcpPort = Net.FreeTcpPort(), MachineName = "DESKTOP-TEST" };
            var sink = new RecordingSink();
            var server = new DesktopServer(cfg, sink, () => store.Save(cfg));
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
}
