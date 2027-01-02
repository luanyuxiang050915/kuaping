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
    private readonly ToolStripMenuItem _miFileAutoSync = new();
    private readonly ToolStripMenuItem _miEdgeSwitch = new();
    private readonly ToolStripMenuItem _miNaturalScroll = new();
    private readonly ToolStripMenuItem _miPinchZoom = new();
    private System.Windows.Forms.Timer? _desktopFollow;
    private readonly ToolStripMenuItem _miSendFile = new();
    private readonly ToolStripMenuItem _miAutoStart = new();

    // 剪贴板同步
    private ClipboardSync? _clipboard;

    // 触控板手势窗口（远程模式下显示）
    private TouchpadOverlay? _touchpad;
    private TouchpadGestureEngine? _touchpadEngine;
    private long _edgeBlockedUntil;
    private float _exitRatio = -1f; // 台式机边缘退出时带来的沿边比例（-1 = 无，热键退出/老对端）
    private volatile bool _desktopRemote;
    private IntPtr _prevForeground;
    private int _forwardedGestures;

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
        _clipboard.FilesCopied += OnLocalFilesCopied;

        // 触控板手势窗口也必须在 UI 线程创建；平时隐藏，进入远程控制时显示并注册
        _touchpadEngine = new TouchpadGestureEngine(_cfg.TouchpadScrollGain, 1.0, _cfg.TouchpadNaturalScroll);
        _touchpad = new TouchpadOverlay(_touchpadEngine);
        _touchpad.Gesture += OnTouchpadGesture;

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
        _miFileAutoSync.Text = "复制文件自动同步";
        _miFileAutoSync.Click += (_, _) => ToggleFileAutoSync();
        _menu.Items.Add(_miFileAutoSync);
        _miSendFile.Text = "发送文件到对端...";
        _miSendFile.Click += (_, _) => ShowSendFileDialog();
        _menu.Items.Add(_miSendFile);
        _miEdgeSwitch.Text = "屏幕边缘穿越";
        _miEdgeSwitch.Click += (_, _) => ToggleEdgeSwitch();
        _menu.Items.Add(_miEdgeSwitch);
        if (!_isDesktop)
        {
            _miNaturalScroll.Text = "触控板自然滚动";
            _miNaturalScroll.Click += (_, _) => ToggleNaturalScroll();
            _menu.Items.Add(_miNaturalScroll);
            _miPinchZoom.Text = "触控板双指缩放（Ctrl+滚轮）";
            _miPinchZoom.Click += (_, _) => TogglePinchZoom();
            _menu.Items.Add(_miPinchZoom);
        }
        _miAutoStart.Text = "开机自启";
        _miAutoStart.Click += (_, _) => ToggleAutoStart();
        _menu.Items.Add(_miAutoStart);
        _menu.Items.Add(Item("打开日志目录", OpenLogFolder));
        _menu.Items.Add(new ToolStripMenuItem($"跨屏键鼠 v{AppInfo.Version}（正式版）") { Enabled = false });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item("退出", () => ExitThread()));

        _menu.Opening += (_, _) =>
        {
            _miAutoStart.Checked = AutoStart.IsEnabled();
            _miClipboard.Checked = _cfg.ClipboardSync;
            _miFileAutoSync.Checked = _cfg.FileAutoSync;
            _miEdgeSwitch.Checked = _cfg.EdgeSwitch;
            _miNaturalScroll.Checked = _cfg.TouchpadNaturalScroll;
            _miPinchZoom.Checked = _cfg.TouchpadPinchZoom;
            _miSendFile.Enabled = _isDesktop ? (_server?.HasClient ?? false) : (_client is { IsConnected: true });
        };
    }

    // ---------------- 被控端 ----------------

    private void StartDesktop()
    {
        _injector = new InputInjector();
        Firewall.EnsureDesktopRules();
        try
        {
            _server = new DesktopServer(_cfg, _injector, SaveConfig, FileReceiver.DefaultDirectory);
            _server.ConfirmPairing = ConfirmPairingOnUi;
            _server.ClientConnected += name =>
            {
                Log.Info($"笔记本已连接: {name}");
                UpdateStatus();
                Notify($"笔记本「{name}」已连接", "已配对，等待它按下热键接管");
            };
            _server.ClientDisconnected += name =>
            {
                Log.Info($"笔记本已断开: {name}");
                if (_desktopRemote) _injector?.RememberPosition();
                _desktopRemote = false;
                _injector?.SetEdgeExit(null);
                UpdateStatus();
            };
            _server.ControlStateChanged += remote =>
            {
                bool wasRemote = _desktopRemote;
                _desktopRemote = remote;
                var inj = _injector;
                if (inj != null && _cfg.EdgeSwitch)
                {
                    if (remote && !wasRemote)
                    {
                        // 进入远程控制：恢复上次离开时的光标位置（贴边自动内缩）；没有记录就放到底边中点
                        if (!inj.RestorePosition(_cfg.DesktopEdge)) inj.PlaceCursorAtEdge(_cfg.DesktopEdge);
                    }
                    else if (!remote && wasRemote)
                    {
                        // 退出远程控制：记住此刻光标位置，下次进入恢复
                        inj.RememberPosition();
                    }
                }
                inj?.SetEdgeExit(remote && _cfg.EdgeSwitch ? _cfg.DesktopEdge : null);
                Log.Info($"远程控制状态: {remote}");
                UpdateStatus();
                if (remote) Notify("笔记本正在控制本机", "在笔记本上按热键即可切回");
            };
            _server.PinChanged += pin =>
            {
                UpdateStatus();
                Notify($"新的配对码：{pin}", "在笔记本上点「配对台式机」输入");
            };
            _server.ClipboardReceived += OnRemoteClipboard;
            _server.FileReceived += OnFileReceived;
            _server.EdgeCrossed += OnDesktopEdgeCrossed;
            _injector.EdgeExitReached += OnDesktopEdgeExitReached;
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
        _capture.EdgeEnterRequested += OnEdgeEnterRequested;
        _capture.KeyCaptured += e => _sender?.EnqueueKey(e);
        _capture.MoveCaptured += (dx, dy) => _sender?.EnqueueMove(dx, dy);
        _capture.ButtonCaptured += (b, down) => _sender?.EnqueueButton(new MouseButtonEvent(b, down));
        _capture.WheelCaptured += (d, h) => _sender?.EnqueueWheel(new MouseWheelEvent(d, h));
        _capture.Failed += msg => Notify("输入钩子异常", msg);
        _capture.SetEdgeEnter(_cfg.EdgeSwitch ? _cfg.LaptopEdge : null);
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

    private void EnterRemote(bool viaEdge = false)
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
        _exitRatio = -1f;
        _capture?.SetRemoteMode(true);
        TouchpadActivity.Clear();
        _prevForeground = Native.GetForegroundWindow();
        Ui(() =>
        {
            _touchpad?.SetActive(true);
            StartDesktopFollow();
        });
        sender.EnqueueReleaseAll();
        sender.EnqueueControlState(true);
        // 边缘穿越进入：把笔记本光标此刻的横向比例发给台式机，让它把光标放到台式机屏幕上等比例的位置（左边→左边）。
        // 热键进入不发落点，台式机会恢复上次离开时的光标位置（没有记录则放到底边中点）。
        if (_cfg.EdgeSwitch && viaEdge)
            sender.EnqueueEdgeCross(0, _capture?.SavedXRatio() ?? 0.5f);
        Log.Info("进入远程控制" + (viaEdge ? "（边缘穿越）" : "（热键）"));
        UpdateStatus();
    }

    private void ExitRemote(string reason)
    {
        if (!_remote) return;
        _remote = false;
        Ui(() =>
        {
            _touchpad?.SetActive(false);
            StopDesktopFollow();
            RestoreForeground();
        });
        TouchpadActivity.Clear();
        // 退出时先把光标放好（边缘退出=按台式机离开的沿边比例等比例落位；热键退出=回到进入前位置），
        // 再恢复光标显示，避免看到光标闪到屏幕中心
        float exitRatio = _exitRatio;
        _exitRatio = -1f;
        _capture?.SetRemoteMode(false, _cfg.EdgeSwitch && !_isDesktop ? _cfg.LaptopEdge : null, exitRatio);
        _edgeBlockedUntil = Environment.TickCount64 + 800;
        var sender = _sender;
        if (sender != null)
        {
            sender.EnqueueReleaseAll();
            sender.EnqueueControlState(false);
        }
        Log.Info($"退出远程控制（{reason}）");
        UpdateStatus();
    }

    /// <summary>退出远程控制后把前台窗口还给进入前的那一个（触控板手势窗口抢过焦点）。</summary>
    private void RestoreForeground()
    {
        var fg = _prevForeground;
        _prevForeground = IntPtr.Zero;
        if (fg == IntPtr.Zero || !Native.IsWindow(fg)) return;
        try
        {
            // 远程期间用户可能用四指滑动切到了别的虚拟桌面：此时绝不能激活旧桌面上的窗口，
            // 否则 Windows 会把整个虚拟桌面切回去（表现：光标一回到笔记本，桌面就被切走了）
            if (!VirtualDesktop.IsWindowOnCurrentDesktop(fg))
            {
                Log.Info("前台窗口在其它虚拟桌面，跳过恢复前台（保留用户当前所在桌面）");
                return;
            }
            if (Native.GetForegroundWindow() != fg) Native.SetForegroundWindow(fg);
        }
        catch { }
    }

    /// <summary>光标碰到笔记本设定的边缘（默认屏幕顶部）：进入远程控制接管台式机。</summary>
    private void OnEdgeEnterRequested()
    {
        if (!_cfg.EdgeSwitch || _remote) return;
        if (Environment.TickCount64 < _edgeBlockedUntil) return;
        if (_client is not { IsConnected: true } || _sender is null) return;
        Ui(() => EnterRemote(viaEdge: true));
    }

    /// <summary>台式机反馈：光标在台式机屏幕上碰到了返回边（direction==1），笔记本切回本机，并按比例把光标落到笔记本触发边。</summary>
    private void OnClientEdgeCrossed(byte direction, float ratio)
    {
        if (direction != 1) return;
        _exitRatio = ratio;
        Ui(() => ExitRemote("边缘穿越"));
    }

    private async Task ConnectAsync(string host, int port, string? pin, bool interactive)
    {
        if (_connecting) return;
        _connecting = true;
        try
        {
            UpdateStatus("正在连接 " + host + "...");
            var result = await KvmClient.ConnectAsync(host, port, _cfg.MachineName, _cfg.PairKey, pin, CancellationToken.None,
                FileReceiver.DefaultDirectory);

            _cfg.PairKey = result.Key;
            _cfg.PeerAddress = host;
            _cfg.PeerPort = port;
            _cfg.PeerName = result.PeerName;
            SaveConfig();

            var sender = new InputSender(result.Client);
            result.Client.Disconnected += OnClientDisconnected;
            result.Client.ClipboardReceived += OnRemoteClipboard;
            result.Client.FileReceived += OnFileReceived;
            result.Client.EdgeCrossed += OnClientEdgeCrossed;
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
            bool fatal = ex is PairingFailedException or PairingRejectedException or AuthenticationFailedException or PairingRequiredException;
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
            case PairingRejectedException:
                return "台式机拒绝了这次配对请求。\n请确认台式机上弹出的「配对请求」确认框里点了「允许配对」（核对设备名和配对码一致）。";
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
            client.FileReceived -= OnFileReceived;
            client.EdgeCrossed -= OnClientEdgeCrossed;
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
            client.FileReceived -= OnFileReceived;
            client.EdgeCrossed -= OnClientEdgeCrossed;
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

    // ---------------- 触控板手势 ----------------

    /// <summary>触控板手势窗口回调（UI 线程）：把滚动 / 缩放 / 多指轻触 / 三指滑动转发给台式机。</summary>
    private void OnTouchpadGesture(TouchpadGesture g)
    {
        if (!_remote) return;
        var sender = _sender;
        if (sender is null) return;

        if (_forwardedGestures < 15)
        {
            _forwardedGestures++;
            Log.Info($"转发手势到台式机#{_forwardedGestures}: {g}");
        }

        switch (g)
        {
            case ScrollGesture s:
                if (s.WheelY != 0)
                    sender.EnqueueWheel(new MouseWheelEvent((short)Math.Clamp(s.WheelY, short.MinValue, short.MaxValue), false));
                if (s.WheelX != 0)
                    sender.EnqueueWheel(new MouseWheelEvent((short)Math.Clamp(s.WheelX, short.MinValue, short.MaxValue), true));
                break;

            case ZoomGesture z:
                if (z.WheelDelta != 0 && _cfg.TouchpadPinchZoom)
                {
                    // 缩放 = Ctrl + 滚轮
                    sender.EnqueueKey(new KeyEvent(true, false, 0xA2, 0x1D));
                    sender.EnqueueWheel(new MouseWheelEvent((short)Math.Clamp(z.WheelDelta, short.MinValue, short.MaxValue), false));
                    sender.EnqueueKey(new KeyEvent(false, false, 0xA2, 0x1D));
                }
                break;

            case TapGesture t:
                // 单指轻触/左键仍由系统正常合成并转发，这里只处理系统不会合成的双指右键、三指中键
                if (t.Fingers == 2)
                {
                    sender.EnqueueButton(new MouseButtonEvent(MouseButtonId.Right, true));
                    sender.EnqueueButton(new MouseButtonEvent(MouseButtonId.Right, false));
                }
                else if (t.Fingers >= 3)
                {
                    sender.EnqueueButton(new MouseButtonEvent(MouseButtonId.Middle, true));
                    sender.EnqueueButton(new MouseButtonEvent(MouseButtonId.Middle, false));
                }
                break;

            case SwipeGesture sw:
                // 三指滑动：上=任务视图(Win+Tab) 下=显示桌面(Win+D) 左=上一个窗口(Alt+Shift+Tab) 右=下一个窗口(Alt+Tab)
                switch (sw.Direction)
                {
                    case SwipeDirection.Up:
                        SendCombo((0x5B, true), (0x09, false));
                        break;
                    case SwipeDirection.Down:
                        SendCombo((0x5B, true), (0x44, false));
                        break;
                    case SwipeDirection.Left:
                        SendCombo((0x12, false), (0x10, false), (0x09, false));
                        break;
                    case SwipeDirection.Right:
                        SendCombo((0x12, false), (0x09, false));
                        break;
                }
                break;
        }
    }

    private void SendCombo(params (ushort Vk, bool Extended)[] keys)
    {
        var sender = _sender;
        if (sender is null || keys.Length == 0) return;
        for (int i = 0; i < keys.Length; i++)
            sender.EnqueueKey(new KeyEvent(true, keys[i].Extended, keys[i].Vk, 0));
        for (int i = keys.Length - 1; i >= 0; i--)
            sender.EnqueueKey(new KeyEvent(false, keys[i].Extended, keys[i].Vk, 0));
    }

    // ---------------- 虚拟桌面跟随（远程期间四指滑动切了桌面，手势窗口要跟过去） ----------------

    private void StartDesktopFollow()
    {
        if (_isDesktop) return;
        if (_desktopFollow is null)
        {
            _desktopFollow = new System.Windows.Forms.Timer { Interval = 600 };
            _desktopFollow.Tick += (_, _) => _touchpad?.FollowCurrentDesktop();
        }
        _desktopFollow.Start();
    }

    private void StopDesktopFollow() => _desktopFollow?.Stop();

    private void ToggleNaturalScroll()
    {
        _cfg.TouchpadNaturalScroll = !_cfg.TouchpadNaturalScroll;
        SaveConfig();
        _touchpadEngine?.Configure(_cfg.TouchpadScrollGain, 1.0, _cfg.TouchpadNaturalScroll);
        Notify(_cfg.TouchpadNaturalScroll ? "已开启触控板自然滚动" : "已关闭触控板自然滚动（传统方向）",
            _cfg.TouchpadNaturalScroll ? "双指上下滑动时内容跟手移动（和笔记本自带触控板一致）" : "双指上滑 = 页面向上滚动（回看前面的内容）");
    }

    private void TogglePinchZoom()
    {
        _cfg.TouchpadPinchZoom = !_cfg.TouchpadPinchZoom;
        SaveConfig();
        Notify(_cfg.TouchpadPinchZoom ? "已开启双指缩放" : "已关闭双指缩放",
            _cfg.TouchpadPinchZoom ? "双指捏合/张开 = Ctrl+滚轮" : "双指只滚动，不再发送 Ctrl+滚轮");
    }

    // ---------------- 文件传输 ----------------

    /// <summary>本机剪贴板里复制了文件（UI 线程）：开启自动同步且已连接时发给对端。</summary>
    private void OnLocalFilesCopied(string[] paths)
    {
        if (!_cfg.FileAutoSync) return;
        bool connected = _isDesktop ? (_server?.HasClient ?? false) : (_client is { IsConnected: true });
        if (!connected) return;

        var files = paths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToArray();
        if (files.Length == 0) return;

        var peer = _isDesktop ? "笔记本" : (_cfg.PeerName ?? "台式机");
        Notify($"正在发送 {files.Length} 个文件到{peer}", string.Join("、", files.Take(3).Select(Path.GetFileName)) +
            (files.Length > 3 ? " 等" : ""));
        _ = SendFilesAsync(files, peer);
    }

    private async Task SendFilesAsync(string[] files, string peer)
    {
        int ok = 0, fail = 0;
        foreach (var file in files)
        {
            try
            {
                bool sent = _isDesktop
                    ? await (_server?.SendFileAsync(file) ?? Task.FromResult(false))
                    : await (_client?.SendFileAsync(file) ?? Task.FromResult(false));
                if (sent) ok++; else fail++;
            }
            catch (Exception ex)
            {
                fail++;
                Log.Warn($"发送文件失败 {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        if (ok > 0 && fail == 0) Notify($"已发送 {ok} 个文件到{peer}", "文件保存在对端的「下载\\LaptopKvm」目录");
        else if (ok > 0) Notify($"已发送 {ok} 个文件，{fail} 个失败", "请检查对端是否仍然连接");
        else if (fail > 0) Notify("文件发送失败", "连接可能已断开，请稍后重试");
    }

    /// <summary>对端发来的文件已保存到本机（网络线程回调）。</summary>
    private void OnFileReceived(string path)
    {
        var name = Path.GetFileName(path);
        Log.Info($"收到文件: {path}");
        Notify($"收到文件：{name}", "已保存到「下载\\LaptopKvm」，可直接在资源管理器里 Ctrl+V 粘贴");
        Ui(() =>
        {
            if (_cfg.ClipboardSync) _clipboard?.ApplyReceivedFiles(new[] { path });
        });
    }

    private void ShowSendFileDialog()
    {
        bool connected = _isDesktop ? (_server?.HasClient ?? false) : (_client is { IsConnected: true });
        if (!connected)
        {
            Notify("未连接对端", "先连接/配对方能发送文件");
            return;
        }
        if (_dialogOpen) return;
        _dialogOpen = true;
        try
        {
            using var dlg = new OpenFileDialog
            {
                Title = "选择要发送到对端的文件",
                Multiselect = true,
                CheckFileExists = true,
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            var files = dlg.FileNames;
            if (files.Length == 0) return;
            var peer = _isDesktop ? "笔记本" : (_cfg.PeerName ?? "台式机");
            Notify($"正在发送 {files.Length} 个文件到{peer}", "文件较大时请保持连接");
            _ = SendFilesAsync(files, peer);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ToggleFileAutoSync()
    {
        _cfg.FileAutoSync = !_cfg.FileAutoSync;
        SaveConfig();
        Notify(_cfg.FileAutoSync ? "已开启文件自动同步" : "已关闭文件自动同步",
            _cfg.FileAutoSync ? "复制文件后自动发送到对端（仍可用菜单手动发送）" : "复制文件不再自动发送");
    }

    // ---------------- 屏幕边缘穿越 ----------------

    private void ToggleEdgeSwitch()
    {
        _cfg.EdgeSwitch = !_cfg.EdgeSwitch;
        SaveConfig();
        if (_isDesktop)
        {
            _injector?.SetEdgeExit(_cfg.EdgeSwitch && _desktopRemote ? _cfg.DesktopEdge : null);
        }
        else
        {
            _capture?.SetEdgeEnter(_cfg.EdgeSwitch ? _cfg.LaptopEdge : null);
        }
        var (edgeName, action) = _isDesktop
            ? (_cfg.DesktopEdge, "控制时把光标移到该边会切回笔记本")
            : (_cfg.LaptopEdge, "光标滑到该边会自动进入远程控制");
        Notify(_cfg.EdgeSwitch ? "已开启屏幕边缘穿越" : "已关闭屏幕边缘穿越",
            _cfg.EdgeSwitch ? $"{EdgeText(edgeName)}：{action}" : "只能用热键切换");
    }

    private static string EdgeText(string edge) => edge switch
    {
        "top" => "屏幕顶部",
        "bottom" => "屏幕底部",
        "left" => "屏幕左边缘",
        "right" => "屏幕右边缘",
        _ => edge,
    };

    /// <summary>笔记本发来的 EdgeCross(0)：把台式机光标放到返回边（默认屏幕底部）内侧，横向位置按笔记本发来的比例。</summary>
    private void OnDesktopEdgeCrossed(byte direction, float ratio)
    {
        if (direction != 0) return;
        _injector?.PlaceCursorAtEdge(_cfg.DesktopEdge, ratio);
    }

    /// <summary>远程控制时台式机光标碰到了返回边：通知笔记本切回本机（带上台式机离开时的沿边比例）。</summary>
    private void OnDesktopEdgeExitReached(float ratio)
    {
        if (!_cfg.EdgeSwitch || !_desktopRemote) return;
        var server = _server;
        if (server is not { HasClient: true }) return;
        Log.Info($"台式机光标到达返回边，通知笔记本切回（沿边比例 {ratio:0.000}）");
        _ = server.SendEdgeCrossAsync(1, ratio);
    }

    // ---------------- 配对确认 ----------------

    /// <summary>台式机端：新的笔记本请求配对时在 UI 线程弹确认框（阻塞网络线程等待结果，最多 45 秒）。</summary>
    private bool ConfirmPairingOnUi(string clientName, string ip, string pin)
    {
        if (_cleanedUp) return false;
        bool result = false;
        try
        {
            if (_marshal.IsHandleCreated && _marshal.InvokeRequired)
            {
                _marshal.Invoke(new Action(() => result = ShowPairConfirm(clientName, ip, pin)));
            }
            else
            {
                result = ShowPairConfirm(clientName, ip, pin);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("配对确认弹窗异常: " + ex.Message);
            result = false;
        }
        Log.Info($"配对确认 {clientName} ({ip}): {(result ? "允许" : "拒绝")}");
        return result;
    }

    private static bool ShowPairConfirm(string clientName, string ip, string pin)
    {
        using var dlg = new PairConfirmDialog(clientName, ip, pin);
        return dlg.ShowDialog() == DialogResult.OK;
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

        var tip = $"跨屏键鼠 v{AppInfo.Version} · " + status;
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
        try { _desktopFollow?.Dispose(); } catch { }
        try { _clipboard?.Dispose(); } catch { }
        try { _touchpad?.Dispose(); } catch { }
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
