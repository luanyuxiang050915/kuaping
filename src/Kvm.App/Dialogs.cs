using System.Drawing;
using Kvm.Core;

namespace Kvm.App;

/// <summary>首次运行选择角色。</summary>
internal sealed class RoleDialog : Form
{
    public string SelectedRole { get; private set; } = "none";

    public RoleDialog()
    {
        Text = "LaptopKvm 首次设置";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 280);
        Font = new Font("Microsoft YaHei UI", 9F);
        TopMost = true;

        var title = new Label
        {
            Text = "这台电脑在键鼠共享里是什么角色？",
            AutoSize = true,
            Location = new Point(24, 22),
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
        };

        var hint = new Label
        {
            Text = "台式机选「被控端」，笔记本选「控制端」。\n两台在同一局域网，配对一次以后自动重连。",
            Location = new Point(24, 56),
            Size = new Size(432, 44),
            ForeColor = SystemColors.GrayText,
        };

        var btnDesktop = new Button
        {
            Text = "台式机 · 被控端\n接收并注入键鼠事件",
            Location = new Point(24, 112),
            Size = new Size(208, 84),
        };
        btnDesktop.Click += (_, _) => { SelectedRole = "desktop"; DialogResult = DialogResult.OK; };

        var btnLaptop = new Button
        {
            Text = "笔记本 · 控制端\n捕获本机键鼠并发送",
            Location = new Point(248, 112),
            Size = new Size(208, 84),
        };
        btnLaptop.Click += (_, _) => { SelectedRole = "laptop"; DialogResult = DialogResult.OK; };

        var btnCancel = new Button
        {
            Text = "取消",
            Location = new Point(376, 224),
            Size = new Size(80, 30),
            DialogResult = DialogResult.Cancel,
        };

        Controls.AddRange(new Control[] { title, hint, btnDesktop, btnLaptop, btnCancel });
        CancelButton = btnCancel;
    }
}

/// <summary>控制端：发现台式机 + 输入配对码。</summary>
internal sealed class PairDialog : Form
{
    private sealed class DiscoveredItem
    {
        public DesktopInfo Info { get; }
        public DiscoveredItem(DesktopInfo info) => Info = info;

        public override string ToString() =>
            $"{Info.Name}  ·  {Info.Address}" + (Info.Paired ? "  （已配对）" : "");
    }

    private readonly int _udpPort;
    private readonly int _defaultTcpPort;
    private readonly ListBox _list = new();
    private readonly TextBox _address = new();
    private readonly TextBox _pin = new();
    private readonly Button _refresh = new();
    private CancellationTokenSource? _cts;

    public string Address => _address.Text.Trim();
    public string Pin => _pin.Text.Trim();

    public PairDialog(int udpPort, int defaultTcpPort, string? lastAddress)
    {
        _udpPort = udpPort;
        _defaultTcpPort = defaultTcpPort;

        Text = "配对台式机";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(470, 430);
        Font = new Font("Microsoft YaHei UI", 9F);
        TopMost = true;

        var lblList = new Label { Text = "局域网内发现的台式机", AutoSize = true, Location = new Point(24, 18) };
        _list.Location = new Point(24, 44);
        _list.Size = new Size(422, 130);
        _list.IntegralHeight = false;
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_list.SelectedItem is DiscoveredItem item)
                _address.Text = $"{item.Info.Address}:{item.Info.TcpPort}";
        };

        _refresh.Text = "重新搜索";
        _refresh.Location = new Point(24, 184);
        _refresh.Size = new Size(96, 28);
        _refresh.Click += (_, _) => RefreshAsync();

        var lblAddr = new Label { Text = "地址", AutoSize = true, Location = new Point(134, 190) };
        _address.Location = new Point(172, 186);
        _address.Size = new Size(274, 26);
        _address.PlaceholderText = "192.168.1.20:45871";
        if (!string.IsNullOrEmpty(lastAddress)) _address.Text = $"{lastAddress}:{defaultTcpPort}";

        var lblPin = new Label { Text = "配对码", AutoSize = true, Location = new Point(24, 228) };
        _pin.Location = new Point(172, 224);
        _pin.Size = new Size(120, 28);
        _pin.MaxLength = 6;
        _pin.Font = new Font("Consolas", 12F);
        _pin.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true;
        };

        var lblHint = new Label
        {
            Text = "配对码在台式机上查看：右键托盘图标 → 显示配对码。\n同一局域网内一般会自动出现在上面的列表里，点一下即可填入地址。",
            Location = new Point(24, 268),
            Size = new Size(422, 60),
            ForeColor = SystemColors.GrayText,
        };

        var btnOk = new Button { Text = "连接", Location = new Point(286, 372), Size = new Size(80, 32) };
        var btnCancel = new Button
        {
            Text = "取消",
            Location = new Point(374, 372),
            Size = new Size(72, 32),
            DialogResult = DialogResult.Cancel,
        };

        btnOk.Click += (_, _) => TryAccept();

        Controls.AddRange(new Control[] { lblList, _list, _refresh, lblAddr, _address, lblPin, _pin, lblHint, btnOk, btnCancel });
        AcceptButton = btnOk;
        CancelButton = btnCancel;
        _list.DoubleClick += (_, _) =>
        {
            if (_list.SelectedItem is DiscoveredItem) TryAccept();
        };
    }

    /// <summary>校验配对码和地址；通过则回填清洗后的地址并关闭对话框。</summary>
    private void TryAccept()
    {
        if (_pin.Text.Trim().Length != 6)
        {
            MessageBox.Show(this, "请输入台式机上显示的 6 位配对码。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _pin.Focus();
            return;
        }
        if (!TryParseAddress(_address.Text, _defaultTcpPort, out var host, out var port))
        {
            MessageBox.Show(this, "地址无法识别。请输入台式机的纯数字 IP，例如 192.168.1.74（不要带中文标点或多余文字）。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _address.Focus();
            return;
        }
        _address.Text = $"{host}:{port}"; // 回填清洗后的地址，用户能看到实际使用的值
        DialogResult = DialogResult.OK;
    }

    public static bool TryParseAddress(string? text, int defaultPort, out string host, out int port) =>
        AddressParser.TryParse(text, defaultPort, out host, out port);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshAsync();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        base.OnFormClosed(e);
    }

    private async void RefreshAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _list.Items.Clear();
        _list.Items.Add("正在搜索局域网内的台式机…");
        _refresh.Enabled = false;
        try
        {
            var list = await DiscoveryClient.DiscoverAsync(_udpPort, TimeSpan.FromSeconds(1.5), ct);
            if (IsDisposed || ct.IsCancellationRequested) return;
            _list.Items.Clear();
            if (list.Count == 0)
            {
                _list.Items.Add("未发现设备，请直接在下方输入台式机的 IP");
                return;
            }
            foreach (var d in list) _list.Items.Add(new DiscoveredItem(d));
            if (list.Count == 1) _list.SelectedIndex = 0; // 只发现一台时直接选中并填入地址
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _list.Items.Clear();
                _list.Items.Add("搜索失败：" + ex.Message);
            }
        }
        finally
        {
            if (!IsDisposed) _refresh.Enabled = true;
        }
    }
}

/// <summary>被控端：有新的笔记本请求配对时弹窗确认（设备名、IP、配对码），45 秒不操作自动拒绝。</summary>
internal sealed class PairConfirmDialog : Form
{
    private readonly Label _countdown = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly DateTime _deadline;

    public PairConfirmDialog(string clientName, string ip, string pin)
    {
        _deadline = DateTime.UtcNow.AddSeconds(45);

        Text = "配对请求";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(420, 300);
        Font = new Font("Microsoft YaHei UI", 9F);
        TopMost = true;

        var title = new Label
        {
            Text = "有一台新的笔记本请求配对",
            AutoSize = true,
            Location = new Point(24, 20),
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
        };

        var info = new Label
        {
            Text = $"设备：{clientName}\nIP：{ip}\n\n请核对笔记本上输入的配对码是否与下面一致，确认是本人的设备再允许：",
            Location = new Point(24, 54),
            Size = new Size(372, 70),
        };

        var lblPin = new Label
        {
            Text = pin,
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(24, 128),
            Size = new Size(372, 60),
            Font = new Font("Consolas", 30F, FontStyle.Bold),
            BackColor = Color.FromArgb(245, 246, 248),
        };

        _countdown.Location = new Point(24, 196);
        _countdown.Size = new Size(372, 20);
        _countdown.TextAlign = ContentAlignment.MiddleCenter;
        _countdown.ForeColor = SystemColors.GrayText;

        var btnAllow = new Button
        {
            Text = "允许配对",
            Location = new Point(210, 240),
            Size = new Size(94, 34),
            DialogResult = DialogResult.OK,
        };
        var btnDeny = new Button
        {
            Text = "拒绝",
            Location = new Point(310, 240),
            Size = new Size(86, 34),
            DialogResult = DialogResult.Cancel,
        };

        Controls.AddRange(new Control[] { title, info, lblPin, _countdown, btnAllow, btnDeny });
        AcceptButton = btnAllow;
        CancelButton = btnDeny;

        _timer.Tick += (_, _) =>
        {
            var left = _deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            _countdown.Text = $"{(int)left.TotalSeconds} 秒内未确认将自动拒绝";
        };
        _timer.Start();
        FormClosed += (_, _) => _timer.Dispose();
    }
}

/// <summary>被控端：展示配对码。</summary>
internal sealed class PinDialog : Form
{
    private readonly Func<bool, (string Pin, DateTime ExpiresUtc)> _getPin;
    private readonly Label _lblPin = new();
    private readonly Label _lblCountdown = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private DateTime _expiresUtc;

    public PinDialog(string machineName, string ips, int port, Func<bool, (string Pin, DateTime ExpiresUtc)> getPin)
    {
        _getPin = getPin;

        Text = "配对码";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 392);
        Font = new Font("Microsoft YaHei UI", 9F);
        TopMost = true;

        var title = new Label
        {
            Text = "在笔记本上输入下面的配对码",
            AutoSize = true,
            Location = new Point(24, 22),
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
        };

        _lblPin.TextAlign = ContentAlignment.MiddleCenter;
        _lblPin.Location = new Point(24, 56);
        _lblPin.Size = new Size(412, 76);
        _lblPin.Font = new Font("Consolas", 36F, FontStyle.Bold);
        _lblPin.BackColor = Color.FromArgb(245, 246, 248);

        _lblCountdown.Location = new Point(24, 140);
        _lblCountdown.Size = new Size(412, 22);
        _lblCountdown.TextAlign = ContentAlignment.MiddleCenter;
        _lblCountdown.ForeColor = SystemColors.GrayText;

        var info = new Label
        {
            Text = $"台式机：{machineName}\nIP：{ips}\n端口：{port}\n\n笔记本托盘图标 → 配对台式机 → 输入配对码",
            Location = new Point(24, 172),
            Size = new Size(412, 110),
            ForeColor = SystemColors.ControlText,
        };

        var btnRegen = new Button { Text = "重新生成", Location = new Point(24, 320), Size = new Size(110, 34) };
        btnRegen.Click += (_, _) => Apply(_getPin(true));

        var btnClose = new Button
        {
            Text = "关闭",
            Location = new Point(326, 320),
            Size = new Size(110, 34),
            DialogResult = DialogResult.Cancel,
        };

        Controls.AddRange(new Control[] { title, _lblPin, _lblCountdown, info, btnRegen, btnClose });
        CancelButton = btnClose;

        Apply(_getPin(false));
        _timer.Tick += (_, _) => UpdateCountdown();
        _timer.Start();
        FormClosed += (_, _) => _timer.Dispose();
    }

    private void Apply((string Pin, DateTime ExpiresUtc) state)
    {
        _lblPin.Text = state.Pin;
        _expiresUtc = state.ExpiresUtc;
        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        var left = _expiresUtc - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            _lblCountdown.Text = "配对码已过期，请点「重新生成」";
            _lblCountdown.ForeColor = Color.Firebrick;
            return;
        }
        _lblCountdown.Text = $"有效期还剩 {(int)left.TotalMinutes}:{left.Seconds:D2}";
        _lblCountdown.ForeColor = SystemColors.GrayText;
    }
}

/// <summary>控制端：修改切换热键。</summary>
internal sealed class HotkeyDialog : Form
{
    private readonly TextBox _box = new();
    private readonly Label _error = new();

    public string HotkeyText => _box.Text.Trim();

    public HotkeyDialog(string current)
    {
        Text = "修改切换热键";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 236);
        Font = new Font("Microsoft YaHei UI", 9F);
        TopMost = true;

        var title = new Label
        {
            Text = "切换热键",
            AutoSize = true,
            Location = new Point(24, 22),
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
        };

        _box.Location = new Point(24, 60);
        _box.Size = new Size(392, 30);
        _box.Font = new Font("Consolas", 12F);
        _box.Text = current;

        var hint = new Label
        {
            Text = "格式：修饰键 + 主键，至少带一个修饰键。\n例如 Ctrl+Alt+F12、Ctrl+Shift+Q、Win+Alt+ScrollLock",
            Location = new Point(24, 100),
            Size = new Size(392, 44),
            ForeColor = SystemColors.GrayText,
        };

        _error.Location = new Point(24, 148);
        _error.Size = new Size(392, 24);
        _error.ForeColor = Color.Firebrick;

        var btnOk = new Button { Text = "确定", Location = new Point(244, 184), Size = new Size(82, 32) };
        var btnCancel = new Button
        {
            Text = "取消",
            Location = new Point(334, 184),
            Size = new Size(82, 32),
            DialogResult = DialogResult.Cancel,
        };

        btnOk.Click += (_, _) =>
        {
            if (!HotkeyDef.TryParse(_box.Text, out _))
            {
                _error.Text = "热键无效：需要一个主键 + 至少一个修饰键";
                return;
            }
            DialogResult = DialogResult.OK;
        };

        Controls.AddRange(new Control[] { title, _box, hint, _error, btnOk, btnCancel });
        AcceptButton = btnOk;
        CancelButton = btnCancel;
    }
}
