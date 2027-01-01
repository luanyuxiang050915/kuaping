using System.Drawing;
using System.Runtime.InteropServices;
using Kvm.Core;

namespace Kvm.App;

/// <summary>
/// 远程模式下的触控板手势窗口：一个全屏置顶、几乎透明（alpha≈3/255，肉眼不可见但参与命中测试）的窗口。
/// 进入远程控制时它会成为前台窗口（不显示在任务栏/Alt+Tab），这样：
///   1) 用 RegisterTouchpadCapableWindow（Win11）把自己注册为「支持触控板」的窗口后，
///      系统把触控板多指手势以 WM_POINTER 消息直接发给本窗口，由 TouchpadGestureEngine 识别；
///   2) 兜底：即使注册不可用或驱动不走 WM_POINTER，触控板栈合成/投递的 WM_MOUSEWHEEL 也会落到本窗口，
///      在 WndProc 里直接拦下来转发（不再依赖鼠标钩子是否能看到）。
/// 两条路径都会调用 TouchpadActivity.Mark()，鼠标钩子据此吞掉重复的注入滚轮。
/// </summary>
internal sealed class TouchpadOverlay : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly TouchpadGestureEngine _engine;
    private readonly Dictionary<uint, TouchpadPoint> _contacts = new();
    private readonly Dictionary<uint, (float X0, float Y0, float W, float H)> _ranges = new();
    private readonly Native.RegisterTouchpadCapableDelegate? _register;
    private readonly bool _supported;
    private bool _active;
    private long _pointerMessages;
    private long _wheelMessages;
    private bool _loggedPointer;
    private bool _loggedWheel;
    private bool _loggedForeignPointerType;

    /// <summary>手势回调（UI 线程）：滚动 / 缩放 / 三指滑动 / 多指轻触。</summary>
    public event Action<TouchpadGesture>? Gesture;

    public long PointerMessageCount => Interlocked.Read(ref _pointerMessages);
    public long WheelMessageCount => Interlocked.Read(ref _wheelMessages);
    public bool IsSupported => _supported;

    public TouchpadOverlay(TouchpadGestureEngine engine)
    {
        _engine = engine;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        Opacity = 0.01; // 分层窗口 alpha≈3/255：肉眼不可见，但非 0 仍参与命中测试
        Bounds = SystemInformation.VirtualScreen;

        _register = Native.TryGetRegisterTouchpadCapable();
        _supported = _register != null;
        var (pads, total) = Native.CountTouchpadDevices();
        Log.Info($"系统 {Environment.OSVersion.VersionString}（build {Environment.OSVersion.Version.Build}），" +
                 $"指针设备 {total} 个，其中触控板 {pads} 个");
        Log.Info(_supported
            ? $"触控板手势窗口：RegisterTouchpadCapableWindow 可用（{Native.RegisterTouchpadCapableSource}）"
            : "触控板手势窗口：当前系统没有 RegisterTouchpadCapableWindow，仅使用窗口滚轮兜底 + 鼠标钩子");
    }

    protected override bool ShowWithoutActivation => false;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW; // 不出现在任务栏和 Alt+Tab
            return cp;
        }
    }

    /// <summary>进入/退出远程模式时由 UI 线程调用。</summary>
    public void SetActive(bool on)
    {
        if (on == _active) return;
        _active = on;
        try
        {
            if (on)
            {
                Bounds = SystemInformation.VirtualScreen;
                Show();
                ActivateOverlay();
                if (_supported)
                {
                    if (!_register!(Handle, true))
                        Log.Warn($"注册触控板窗口失败，错误码 {Marshal.GetLastWin32Error()}");
                    else
                        Log.Info("已注册为触控板手势窗口");
                }
                Log.Info($"触控板手势窗口已激活（前台={Native.GetForegroundWindow() == Handle}）");
            }
            else
            {
                ResetContacts();
                if (_supported && IsHandleCreated)
                {
                    try { _register!(Handle, false); } catch { }
                }
                Hide();
                Log.Info($"本次远程：触控板指针消息 {PointerMessageCount} 条，窗口滚轮消息 {WheelMessageCount} 条");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("切换触控板手势窗口失败: " + ex.Message);
        }
    }

    /// <summary>把自己切到前台并拿到焦点（后台进程 SetForegroundWindow 可能被拒，用 AttachThreadInput 绕过前台锁）。</summary>
    private void ActivateOverlay()
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? Native.GetWindowThreadProcessId(fg, out _) : 0;
            uint myThread = Native.GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != myThread && Native.AttachThreadInput(myThread, fgThread, true);
            try
            {
                Native.BringWindowToTop(Handle);
                Native.SetForegroundWindow(Handle);
                Native.SetFocus(Handle);
            }
            finally
            {
                if (attached) Native.AttachThreadInput(myThread, fgThread, false);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("激活触控板手势窗口失败: " + ex.Message);
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case Native.WM_POINTERDOWN:
            case Native.WM_POINTERUPDATE:
            case Native.WM_POINTERUP:
                HandlePointer(m.Msg, m.WParam);
                return; // 不调基类：避免 DefWindowProc 把指针消息再转成滚轮

            case Native.WM_POINTERCAPTURECHANGED:
                ResetContacts();
                return;

            case Native.WM_MOUSEWHEEL:
            case Native.WM_MOUSEHWHEEL:
                if (_active)
                {
                    HandleWheel(m.Msg, m.WParam);
                    return; // 吞掉，不再交给默认处理
                }
                break;
        }
        base.WndProc(ref m);
    }

    /// <summary>兜底路径：触控板栈合成/投递的滚轮消息直接落到了本窗口。</summary>
    private void HandleWheel(int msg, IntPtr wParam)
    {
        int delta = unchecked((short)((long)wParam >> 16));
        if (delta == 0) return;
        TouchpadActivity.Mark();
        Interlocked.Increment(ref _wheelMessages);
        if (!_loggedWheel)
        {
            _loggedWheel = true;
            Log.Info($"触控板手势窗口收到窗口滚轮消息（兜底路径生效）：delta={delta}，{(msg == Native.WM_MOUSEHWHEEL ? "横向" : "纵向")}");
        }
        bool horizontal = msg == Native.WM_MOUSEHWHEEL;
        Raise(horizontal ? new ScrollGesture(delta, 0) : new ScrollGesture(0, delta));
    }

    private void HandlePointer(int msg, IntPtr wParam)
    {
        try
        {
            uint pointerId = (uint)((long)wParam & 0xFFFF);
            if (!Native.GetPointerInfo(pointerId, out var info)) return;

            if (info.pointerType != Native.PT_TOUCHPAD)
            {
                if (!_loggedForeignPointerType)
                {
                    _loggedForeignPointerType = true;
                    Log.Info($"触控板手势窗口收到非触控板指针：pointerType={info.pointerType}（期望 {Native.PT_TOUCHPAD}）");
                }
                return;
            }

            TouchpadActivity.Mark();
            long n = Interlocked.Increment(ref _pointerMessages);
            if (!_loggedPointer)
            {
                _loggedPointer = true;
                Log.Info($"触控板手势窗口收到首条 WM_POINTER（msg=0x{msg:X}，pointerId={pointerId}，计数={n}）");
            }

            if (msg == Native.WM_POINTERUP)
            {
                _contacts.Remove(pointerId);
                _ranges.Remove(pointerId);
            }
            else
            {
                _contacts[pointerId] = Normalize(pointerId, in info);
            }

            var events = _engine.Update(_contacts, Environment.TickCount64);
            for (int i = 0; i < events.Count; i++) Raise(events[i]);
        }
        catch (Exception ex)
        {
            Log.Warn("处理触控板指针消息失败: " + ex.Message);
        }
    }

    private void Raise(TouchpadGesture gesture)
    {
        try { Gesture?.Invoke(gesture); }
        catch (Exception ex) { Log.Error("触控板手势处理异常", ex); }
    }

    /// <summary>把触控板的 himetric 设备坐标归一化到 0..1（左上为原点）。</summary>
    private TouchpadPoint Normalize(uint pointerId, in Native.POINTER_INFO info)
    {
        if (!_ranges.TryGetValue(pointerId, out var r))
        {
            r = QueryRange(info.sourceDevice);
            _ranges[pointerId] = r;
        }
        float x = (info.ptHimetricLocation.X - r.X0) / r.W;
        float y = (info.ptHimetricLocation.Y - r.Y0) / r.H;
        return new TouchpadPoint(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f));
    }

    private static (float X0, float Y0, float W, float H) QueryRange(IntPtr device)
    {
        if (device != IntPtr.Zero &&
            Native.GetPointerDeviceRects(device, out var dev, out _) &&
            dev.right > dev.left && dev.bottom > dev.top)
        {
            return (dev.left, dev.top, dev.right - dev.left, dev.bottom - dev.top);
        }
        return (0f, 0f, 10000f, 6000f); // 取不到设备范围时按 100mm × 60mm 触控板兜底（himetric 单位 0.01mm）
    }

    private void ResetContacts()
    {
        _contacts.Clear();
        _ranges.Clear();
        try { _engine.Update(_contacts, Environment.TickCount64); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        try { if (_active && _supported && IsHandleCreated) _register!(Handle, false); } catch { }
        _active = false;
        base.Dispose(disposing);
    }
}
