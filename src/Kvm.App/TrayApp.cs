using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using Kvm.Core;

namespace Kvm.App;

internal sealed class TrayApp : ApplicationContext
{
    private readonly KvmConfig _cfg;
    private readonly ConfigStore _store;
    private readonly StartupOptions _opts;
    private readonly bool _isDesktop;
    private readonly Control _marshal = new();
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private Icon? _currentIcon;

    private readonly ToolStripMenuItem _miStatus = new() { Enabled = false };
    private readonly ToolStripMenuItem _miToggle = new();
    private readonly ToolStripMenuItem _miReconnect = new();
    private readonly ToolStripMenuItem _miPair = new();
    private readonly ToolStripMenuItem _miShowPin = new();
    private readonly ToolStripMenuItem _miUnpair = new();
    private readonly ToolStripMenuItem _miHotkey = new();
    private readonly ToolStripMenuItem _miClipboard = new();
    private readonly ToolStripMenuItem _miAutoStart = new();

    // 剪贴板同步
    private ClipboardSync? _clipboard;

    // 被控端
    private DesktopServer? _server;
    private InputInjector? _injector;
    private DiscoveryResponder? _discovery;

    // 控制端
    private InputCapture? _capture;
    private volatile KvmClient? _client;
    private volatile InputSender? _sender;
    private System.Threading.Timer? _reconnectTimer;
    private volatile bool _remote;
    private volatile bool _connecting;
    private bool _dialogOpen;
    private bool _cleanedUp;
    private bool _failed;

    /// <summary>启动阶段就失败（如端口被占用），此时不要进入消息循环。</summary>
    public bool StartupFailed => _failed;

    public TrayApp(KvmConfig cfg, ConfigStore store, StartupOptions opts)
    {
        _cfg = cfg;
        _store = store;
        _opts = opts;
        _isDesktop = cfg.Role == "desktop";

        _ = _marshal.Handle; // 让 UI 线程同步上下文就绪，后台线程才能投递状态更新
        BuildMenu();

        _icon = new NotifyIcon
        {
            ContextMenuStrip = _menu,
            Visible = true,
            Text = "LaptopKvm",
            Icon = SystemIcons.Application,
        };
        _icon.DoubleClick += (_, _) =>
        {
            if (_isDesktop) ShowPairingDialog();
            else ToggleRemote();
        };

        // 剪贴板监听必须在 UI（STA）线程创建，先于网络会话建立，避免漏掉最早的变化
        _clipboard = new ClipboardSync(() => _cfg.ClipboardSync);
        _clipboard.LocalChanged += OnLocalClipboardChanged;

        if (_isDesktop) StartDesktop();
        else StartLaptop();
    }

    // ---------------- 菜单 ----------------

    private ToolStripMenuItem Item(string text, Action onClick)
    {
        var mi = new ToolStripMenuItem(text);
        mi.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex)
            {
                Log.Error("菜单操作异常", ex);
                MessageBox.Show("操作失败：" + ex.Message, "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        return mi;
    }

    private void BuildMenu()
    {
        _menu.Items.Add(_miStatus);
        _menu.Items.Add(new ToolStripSeparator());

        if (_isDesktop)
        {
            _miShowPin.Text = "显示配对码...";
            _miShowPin.Click += (_, _) => ShowPairingDialog();
            _miUnpair.Text = "解除配对";
            _miUnpair.Click += (_, _) => Unpair();
            _menu.Items.Add(_miShowPin);
            _menu.Items.Add(_miUnpair);
        }
        else
        {
            _miToggle.Click += (_, _) => ToggleRemote();
            _miReconnect.Text = "立即重连";
            _miReconnect.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(_cfg.PeerAddress))
                {
                    ShowPairDialog();
                    return;
                }
                DisconnectCurrent();
                _ = ConnectAsync(_cfg.PeerAddress!, _cfg.PeerPort, null, false);
            };
            _miPair.Text = "配对台式机...";
            _miPair.Click += (_, _) => ShowPairDialog();
            _miHotkey.Text = "修改热键...";
            _miHotkey.Click += (_, _) => ShowHotkeyDialog();
            _menu.Items.Add(_miToggle);
            _menu.Items.Add(_miReconnect);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miPair);
            _menu.Items.Add(_miHotkey);
        }

        _menu.Items.Add(new ToolStripSeparator());
        _miClipboard.Text = "剪贴板同步";
        _miClipboard.Click += (_, _) => ToggleClipboardSync();
        _menu.Items.Add(_miClipboard);
        _miAutoStart.Text = "开机自启";
        _miAutoStart.Click += (_, _) => ToggleAutoStart();
        _menu.Items.Add(_miAutoStart);
        _menu.Items.Add(Item("打开日志目录", OpenLogFolder));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item("退出", () => ExitThread()));

        _menu.Opening += (_, _) =>
        {
            _miAutoStart.Checked = AutoStart.IsEnabled();
            _miClipboard.Checked = _cfg.ClipboardSync;
        };
    }

    // ---------------- 被控端 ----------------

    private void StartDesktop()
    {
        _injector = new InputInjector();
        Firewall.EnsureDesktopRules();
        try
        {
            _server = new DesktopServer(_cfg, _injector, SaveConfig);
            _server.ClientConnected += name =>
            {
                Log.Info($"笔记本已连接: {name}");
                UpdateStatus();
                Notify($"笔记本「{name}」已连接", "已配对，等待它按下热键接管");
            };
            _server.ClientDisconnected += name =>
            {
                Log.Info($"笔记本已断开: {name}");
                UpdateStatus();
            };
            _server.ControlStateChanged += remote =>
            {
                UpdateStatus();
                if (remote) Notify("笔记本正在控制本机", "在笔记本上按热键即可切回");
            };
            _server.PinChanged += pin =>
            {
                UpdateStatus();
                Notify($"新的配对码：{pin}", "在笔记本上点「配对台式机」输入");
            };
            _server.ClipboardReceived += OnRemoteClipboard;
            _server.Start();

            _discovery = new DiscoveryResponder(_cfg.UdpPort, _cfg.MachineName, _cfg.TcpPort, () => _server?.IsPaired ?? false);
            _discovery.Start();
        }
        catch (Exception ex)
        {
            Log.Error("被控端启动失败", ex);
            MessageBox.Show(
                $"被控端启动失败：{ex.Message}\n\n可能是端口 {_cfg.TcpPort} 被占用，或有另一个 LaptopKvm 正在运行。",
                "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _failed = true;
            Cleanup();
            return;
        }

        if (!_server.IsPaired) _server.EnsurePin();
        UpdateStatus();
        if (_opts.ShowPinOnStart) ShowPairingDialog();
    }

    private void Unpair()
    {
        if (_server == null) return;
        var r = MessageBox.Show("解除配对后，笔记本需要重新输入配对码才能连接。继续？", "LaptopKvm",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes) return;
        _server.Unpair();
        _server.EnsurePin();
        UpdateStatus();
        Notify("已解除配对", "请把新的配对码告诉笔记本");
    }

    private void ShowPairingDialog()
    {
        if (_server == null || _dialogOpen) return;
        _dialogOpen = true;
        try
        {
            using var dlg = new PinDialog(_cfg.MachineName, GetLocalIps(), _cfg.TcpPort, forceNew =>
            {
                var pin = _server.EnsurePin(forceNew);
                return (pin, _server.PinExpiresUtc ?? DateTime.UtcNow.AddMinutes(5));
            });
            dlg.ShowDialog();
            UpdateStatus();
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ---------------- 控制端 ----------------

    private void StartLaptop()
    {
        if (!HotkeyDef.TryParse(_cfg.Hotkey, out var def))
        {
            def = new HotkeyDef(true, true, false, false, 0x7B);
            _cfg.Hotkey = def.ToString();
            SaveConfig();
        }

        _capture = new InputCapture(new HotkeyStateMachine(def));
        _capture.ToggleRequested += ToggleRemote;
        _capture.KeyCaptured += e => _sender?.EnqueueKey(e);
        _capture.MoveCaptured += (dx, dy) => _sender?.EnqueueMove(dx, dy);
        _capture.ButtonCaptured += (b, down) => _sender?.EnqueueButton(new MouseButtonEvent(b, down));
        _capture.WheelCaptured += (d, h) => _sender?.EnqueueWheel(new MouseWheelEvent(d, h));
        _capture.Failed += msg => Notify("输入钩子异常", msg);
        _capture.Start();

        UpdateStatus();

        if (_cfg.PairKey is null || string.IsNullOrEmpty(_cfg.PeerAddress))
        {
            Ui(ShowPairDialog);
        }
        else
        {
            _ = ConnectAsync(_cfg.PeerAddress, _cfg.PeerPort, null, false);
        }
    }

    private void ToggleRemote()
    {
        if (_isDesktop) return;
        if (_remote) ExitRemote("热键");
        else EnterRemote();
    }

    private void EnterRemote()
    {
        var client = _client;
        var sender = _sender;
        if (client is not { IsConnected: true } || sender is null)
        {
            UpdateStatus();
            Notify("未连接台式机", "先配对并连上台式机，再按热键切换");
            return;
        }

        _remote = true;
        _capture?.SetRemoteMode(true);
        sender.EnqueueReleaseAll();
        sender.EnqueueControlState(true);
        Log.Info("进入远程控制");
        UpdateStatus();
    }

    private void ExitRemote(string reason)
    {
        if (!_remote) return;
        _remote = false;
        _capture?.SetRemoteMode(false);
        var sender = _sender;
        if (sender != null)
        {
            sender.EnqueueReleaseAll();
            sender.EnqueueControlState(false);
        }
        Log.Info($"退出远程控制（{reason}）");
        UpdateStatus();
    }

    private async Task ConnectAsync(string host, int port, string? pin, bool interactive)
    {
        if (_connecting) return;
        _connecting = true;
        try
        {
            UpdateStatus("正在连接 " + host + "...");
            var result = await KvmClient.ConnectAsync(host, port, _cfg.MachineName, _cfg.PairKey, pin, CancellationToken.None);

            _cfg.PairKey = result.Key;
            _cfg.PeerAddress = host;
            _cfg.PeerPort = port;
            _cfg.PeerName = result.PeerName;
            SaveConfig();

            var sender = new InputSender(result.Client);
            result.Client.Disconnected += OnClientDisconnected;
            result.Client.ClipboardReceived += OnRemoteClipboard;
            _sender = sender;
            _client = result.Client;

            _reconnectTimer?.Dispose();
            _reconnectTimer = null;
            Log.Info(result.NewlyPaired
                ? $"配对成功并已连接 {result.PeerName} ({host}:{port})"
                : $"已连接 {result.PeerName} ({host}:{port})");
            UpdateStatus();
            if (result.NewlyPaired)
                Notify("配对成功", $"已连接到 {result.PeerName}，按 {_cfg.Hotkey} 接管台式机");
        }
        catch (Exception ex)
        {
            bool fatal = ex is PairingFailedException or AuthenticationFailedException or PairingRequiredException;
            bool invalidAddress = ex is SocketException { SocketErrorCode: SocketError.HostNotFound };
            Log.Warn($"连接失败 {host}:{port}: {ex.GetType().Name} {ex.Message}");
            UpdateStatus(fatal ? "配对失效，请重新配对" : invalidAddress ? "地址无效，请重新配对" : "未连接台式机，重连中...");
            if (interactive)
            {
                var msg = DescribeConnectError(ex, host, port);
                Ui(() => MessageBox.Show(msg, "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Warning));
            }
            if (!fatal && !invalidAddress) ScheduleReconnect();
        }
        finally
        {
            _connecting = false;
        }
    }

    private static string DescribeConnectError(Exception ex, string host, int port)
    {
        switch (ex)
        {
            case PairingFailedException:
                return "配对码错误或已过期，请在台式机上重新查看配对码。";
            case AuthenticationFailedException:
                return "认证失败：台式机可能重置过配对，请重新配对。";
            case PairingRequiredException:
                return "需要配对码，请点「配对台式机」输入。";
            case SocketException se:
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound =>
                        $"地址「{host}」无法识别。\n请输入台式机的纯数字 IP，例如 192.168.1.74（不要带中文标点或多余文字）。",
                    SocketError.ConnectionRefused =>
                        $"台式机 {host}:{port} 拒绝连接。\n请确认台式机上运行的是「被控端」且没有退出。",
                    SocketError.TimedOut =>
                        $"连接 {host}:{port} 超时。\n请确认两台电脑在同一局域网、台式机端程序正在运行，并检查台式机防火墙是否放行 45871 端口。",
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                        $"无法到达 {host}：请检查两台电脑是否连接在同一个局域网。",
                    _ => $"连接 {host}:{port} 失败：{se.Message}（{se.SocketErrorCode}）",
                };
            case OperationCanceledException:
                return $"连接 {host}:{port} 超时。\n请确认台式机端程序正在运行，并检查台式机防火墙是否放行 45871 端口。";
            default:
                return $"连接 {host}:{port} 失败：{ex.Message}";
        }
    }

    private void OnClientDisconnected()
    {
        if (_remote) ExitRemote("连接断开");

        var client = Interlocked.Exchange(ref _client, null);
        var sender = Interlocked.Exchange(ref _sender, null);
        if (client != null)
        {
            client.Disconnected -= OnClientDisconnected;
            client.ClipboardReceived -= OnRemoteClipboard;
        }
        Log.Info("与台式机的连接已断开");

        UpdateStatus("已断开，重连中...");
        Task.Run(() =>
        {
            try { sender?.Dispose(); } catch { }
            try { if (client != null) _ = client.DisposeAsync().AsTask(); } catch { }
        });
        ScheduleReconnect();
    }

    private void ScheduleReconnect()
    {
        var address = _cfg.PeerAddress;
        if (string.IsNullOrEmpty(address)) return;
        _reconnectTimer?.Dispose();
        _reconnectTimer = new System.Threading.Timer(_ =>
        {
            if (_client is { IsConnected: true } || _connecting) return;
            _ = ConnectAsync(address, _cfg.PeerPort, null, false);
        }, null, 2500, Timeout.Infinite);
    }

    private void DisconnectCurrent()
    {
        if (_remote) ExitRemote("断开连接");
        var client = Interlocked.Exchange(ref _client, null);
        var sender = Interlocked.Exchange(ref _sender, null);
        if (client != null)
        {
            client.Disconnected -= OnClientDisconnected;
            client.ClipboardReceived -= OnRemoteClipboard;
        }
        Task.Run(() =>
        {
            try { sender?.Dispose(); } catch { }
            try { if (client != null) _ = client.DisposeAsync().AsTask(); } catch { }
        });
        UpdateStatus();
    }

    private void ShowPairDialog()
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try
        {
            using var dlg = new PairDialog(_cfg.UdpPort, _cfg.TcpPort, _cfg.PeerAddress);
            if (dlg.ShowDialog() != DialogResult.OK) return;
            if (!PairDialog.TryParseAddress(dlg.Address, _cfg.TcpPort, out var host, out var port)) return;

            DisconnectCurrent();
            _ = ConnectAsync(host, port, dlg.Pin, true);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ShowHotkeyDialog()
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try
        {
            using var dlg = new HotkeyDialog(_cfg.Hotkey);
            if (dlg.ShowDialog() != DialogResult.OK) return;
            _cfg.Hotkey = dlg.HotkeyText;
            SaveConfig();
            if (HotkeyDef.TryParse(_cfg.Hotkey, out var def)) _capture?.UpdateHotkey(def);
            UpdateStatus();
            Notify("热键已更新", $"现在是 {_cfg.Hotkey}");
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ---------------- 剪贴板同步 ----------------

    private void OnLocalClipboardChanged(ClipboardContent content)
    {
        if (_isDesktop)
        {
            var server = _server;
            if (server is { HasClient: true }) _ = server.SendClipboardAsync(content);
        }
        else
        {
            var client = _client;
            if (client is { IsConnected: true }) _ = client.SendClipboardAsync(content);
        }
    }

    /// <summary>收到对端剪贴板（网络线程回调）：解码后切到 UI 线程写入本机剪贴板。</summary>
    private void OnRemoteClipboard(ClipboardFormat format, byte[] payload)
    {
        var content = ClipboardContent.FromPayload(format, payload);
        if (content is null) return;
        Ui(() => _clipboard?.ApplyRemote(content));
    }

    private void ToggleClipboardSync()
    {
        _cfg.ClipboardSync = !_cfg.ClipboardSync;
        SaveConfig();
        if (_cfg.ClipboardSync)
            Notify("已开启剪贴板同步", "任一端复制的文本和图片都会同步到另一端");
        else
            Notify("已关闭剪贴板同步", "两端剪贴板不再互通");
    }

    // ---------------- 通用 ----------------

    private void ToggleAutoStart()
    {
        if (AutoStart.IsEnabled())
        {
            if (AutoStart.Disable(out var err)) Notify("已关闭开机自启", "登录时不再自动启动");
            else MessageBox.Show("关闭开机自启失败：" + err, "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            MessageBox.Show("无法获取程序路径。", "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (AutoStart.Enable(exe, _cfg.Role, out var error))
            Notify("已开启开机自启", "登录后自动以管理员权限启动，无 UAC 弹窗");
        else
            MessageBox.Show("开启开机自启失败：" + error, "LaptopKvm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OpenLogFolder()
    {
        var dir = Log.LogDirectory;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void SaveConfig()
    {
        try { _store.Save(_cfg); }
        catch (Exception ex) { Log.Error("保存配置失败", ex); }
    }

    private static string GetLocalIps()
    {
        try
        {
            var ips = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
            return ips.Count > 0 ? string.Join(" / ", ips) : "未获取到局域网 IP";
        }
        catch
        {
            return "未获取到局域网 IP";
        }
    }

    private void UpdateStatus(string? text = null) => Ui(() => ApplyStatus(text));

    private void ApplyStatus(string? text)
    {
        string status;
        Color color;

        if (_isDesktop)
        {
            bool connected = _server?.HasClient ?? false;
            bool paired = _server?.IsPaired ?? false;
            if (connected) { status = "被控端 · 笔记本已连接"; color = TrayIcons.Green; }
            else if (paired) { status = "被控端 · 已配对，等待连接"; color = TrayIcons.Green; }
            else { status = "被控端 · 未配对，等待笔记本配对"; color = TrayIcons.Blue; }
        }
        else
        {
            if (_remote) { status = $"控制中 → {_cfg.PeerName}"; color = TrayIcons.Red; }
            else if (_client is { IsConnected: true }) { status = $"已连接 {_cfg.PeerName}（本机模式）"; color = TrayIcons.Blue; }
            else { status = text ?? "未连接台式机"; color = TrayIcons.Gray; }
        }

        _miStatus.Text = status;
        _miToggle.Text = _remote ? "切回本机" : $"接管台式机 ({_cfg.Hotkey})";

        var tip = "LaptopKvm · " + status;
        _icon.Text = tip.Length <= 63 ? tip : tip[..63];
        SetIcon(color);
    }

    private void SetIcon(Color color)
    {
        try
        {
            var icon = TrayIcons.Create(color);
            var old = _currentIcon;
            _currentIcon = icon;
            _icon.Icon = icon;
            old?.Dispose();
        }
        catch { }
    }

    private void Notify(string title, string text)
    {
        Ui(() =>
        {
            try { _icon.ShowBalloonTip(2500, title, text, ToolTipIcon.Info); } catch { }
        });
    }

    private void Ui(Action action)
    {
        try
        {
            if (_cleanedUp) return;
            if (_marshal.IsHandleCreated && _marshal.InvokeRequired) _marshal.BeginInvoke(action);
            else action();
        }
        catch
        {
            // 程序退出过程中控件已释放，忽略
        }
    }

    protected override void ExitThreadCore()
    {
        Cleanup();
        base.ExitThreadCore();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        Log.Info("退出");
        try { if (_remote) ExitRemote("程序退出"); } catch { }
        try { _reconnectTimer?.Dispose(); } catch { }
        try { _clipboard?.Dispose(); } catch { }
        try { _capture?.Dispose(); } catch { }
        try { _sender?.Dispose(); } catch { }
        try { if (_client != null) _ = _client.DisposeAsync().AsTask(); } catch { }
        try { _discovery?.Dispose(); } catch { }
        try { if (_server != null) _ = _server.DisposeAsync().AsTask(); } catch { }
        try { _icon.Visible = false; _icon.Dispose(); } catch { }
        try { _currentIcon?.Dispose(); } catch { }
        try { _marshal.Dispose(); } catch { }
    }
}
