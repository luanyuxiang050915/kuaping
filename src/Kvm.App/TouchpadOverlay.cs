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
    private long _lastFollowTry;
    private long _pointerMessages;
    private long _wheelMessages;
    private long _gesturesTotal;
    private bool _loggedPointer;
    private bool _loggedWheel;
    private bool _loggedForeignPointerType;
    private int _samplesLogged;
    private int _gesturesLogged;
    private bool _framePathLogged;
    private bool _frameUnavailableLogged;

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
                // 手势窗口可能还留在之前的虚拟桌面（启动时所在的桌面）：先挪到当前桌面，
                // 否则 Show/SetForegroundWindow 会把整个虚拟桌面切回去
                if (!VirtualDesktop.IsWindowOnCurrentDesktop(Handle) && VirtualDesktop.MoveToCurrentDesktop(Handle))
                    Log.Info("触控板手势窗口已移到当前虚拟桌面");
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
                Log.Info($"本次远程：触控板指针消息 {PointerMessageCount} 条，窗口滚轮消息 {WheelMessageCount} 条，识别出手势 {Interlocked.Read(ref _gesturesTotal)} 个");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("切换触控板手势窗口失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 远程期间用户用四指滑动切换了虚拟桌面：手势窗口跟到当前桌面并重新拿到前台，
    /// 否则窗口不在当前桌面，系统的 WM_POINTER 不会发给它（双指手势失效）。
    /// 由 UI 线程定时调用（约 600ms 一次），每 1.5 秒最多尝试一次。
    /// </summary>
    public void FollowCurrentDesktop()
    {
        if (!_active) return;
        try
        {
            if (VirtualDesktop.IsWindowOnCurrentDesktop(Handle)) return;
            long now = Environment.TickCount64;
            if (now - _lastFollowTry < 1500) return;
            _lastFollowTry = now;
            if (!VirtualDesktop.MoveToCurrentDesktop(Handle)) return;
            ActivateOverlay();
            Log.Info($"虚拟桌面已切换：触控板手势窗口已跟到当前桌面（前台={Native.GetForegroundWindow() == Handle}）");
        }
        catch (Exception ex)
        {
            Log.Warn("跟随虚拟桌面失败: " + ex.Message);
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
            if (_samplesLogged < 30)
            {
                _samplesLogged++;
                Log.Info($"指针样本#{_samplesLogged}: msg=0x{msg:X} id={pointerId} frame={info.frameId} flags=0x{info.pointerFlags:X} " +
                         $"px=({info.ptPixelLocation.X},{info.ptPixelLocation.Y}) " +
                         $"himetric=({info.ptHimetricLocation.X},{info.ptHimetricLocation.Y}) " +
                         $"raw=({info.ptHimetricLocationRaw.X},{info.ptHimetricLocationRaw.Y})");
            }

            // 优先按「帧」取全部触点（官方做法）：一帧只处理一次，避免同一帧多条消息重复计算
            if (!TryApplyFrame(pointerId, msg))
            {
                if (msg == Native.WM_POINTERUP)
                {
                    _contacts.Remove(pointerId);
                    _ranges.Remove(pointerId);
                }
                else
                {
                    _contacts[pointerId] = Normalize(pointerId, in info);
                }
            }

            if (_samplesLogged <= 30)
            {
                var parts = new List<string>(_contacts.Count);
                foreach (var kv in _contacts) parts.Add($"{kv.Key}=({kv.Value.X:F3},{kv.Value.Y:F3})");
                Log.Info($"  触点 {_contacts.Count} 个: {string.Join(" ", parts)}");
            }

            var events = _engine.Update(_contacts, Environment.TickCount64);
            for (int i = 0; i < events.Count; i++) Raise(events[i]);
        }
        catch (Exception ex)
        {
            Log.Warn("处理触控板指针消息失败: " + ex.Message);
        }
    }

    /// <summary>用 GetPointerFrameTouchpadInfo 取当前帧的全部触点并跳过同帧剩余消息。返回 false 时调用方退回逐条处理。</summary>
    private bool TryApplyFrame(uint pointerId, int msg)
    {
        try
        {
            uint count = 0;
            if (!Native.GetPointerFrameTouchpadInfo(pointerId, ref count, null))
            {
                if (!_frameUnavailableLogged)
                {
                    _frameUnavailableLogged = true;
                    Log.Info($"GetPointerFrameTouchpadInfo 不可用（错误码 {Marshal.GetLastWin32Error()}），退回逐条处理指针消息");
                }
                return false;
            }
            if (count == 0)
            {
                if (msg != Native.WM_POINTERUP) return false;
                _contacts.Clear();
                Native.SkipPointerFrameMessages(pointerId);
                return true;
            }
            if (count > 16) count = 16;
            var arr = new Native.POINTER_TOUCH_INFO[count];
            uint got = count;
            if (!Native.GetPointerFrameTouchpadInfo(pointerId, ref got, arr)) return false;

            _contacts.Clear();
            for (int i = 0; i < got; i++)
            {
                var pi = arr[i].pointerInfo;
                if (pi.pointerType != Native.PT_TOUCHPAD) continue;
                _contacts[pi.pointerId] = Normalize(pi.pointerId, in pi);
            }
            if (!_framePathLogged)
            {
                _framePathLogged = true;
                Log.Info($"已改用整帧处理触控板指针（首帧 {got} 个触点）");
            }
            Native.SkipPointerFrameMessages(pointerId);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            if (!_frameUnavailableLogged)
            {
                _frameUnavailableLogged = true;
                Log.Info("当前系统没有 GetPointerFrameTouchpadInfo，退回逐条处理指针消息");
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void Raise(TouchpadGesture gesture)
    {
        Interlocked.Increment(ref _gesturesTotal);
        if (_gesturesLogged < 20)
        {
            _gesturesLogged++;
            Log.Info($"手势#{_gesturesLogged}: {gesture}");
        }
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
        int hx = info.ptHimetricLocation.X;
        int hy = info.ptHimetricLocation.Y;
        if (hx == 0 && hy == 0 && (info.ptHimetricLocationRaw.X != 0 || info.ptHimetricLocationRaw.Y != 0))
        {
            // 个别驱动只在 Raw 字段填真实坐标
            hx = info.ptHimetricLocationRaw.X;
            hy = info.ptHimetricLocationRaw.Y;
        }
        float x = (hx - r.X0) / r.W;
        float y = (hy - r.Y0) / r.H;
        return new TouchpadPoint(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f));
    }

    private static (float X0, float Y0, float W, float H) QueryRange(IntPtr device)
    {
        if (device != IntPtr.Zero && Native.GetPointerDeviceRects(device, out var dev, out var disp))
        {
            float w = dev.right - dev.left;
            float h = dev.bottom - dev.top;
            // himetric 单位 0.01mm：正常触控板宽 20~600mm、高 15~500mm，超出说明取到的范围不可信
            bool sane = w >= 2000 && w <= 60000 && h >= 1500 && h <= 50000;
            Log.Info($"触控板设备范围: left={dev.left} top={dev.top} right={dev.right} bottom={dev.bottom}（{w}×{h} himetric），" +
                     $"屏幕 {disp.left},{disp.top},{disp.right},{disp.bottom} → {(sane ? "采用设备范围" : "范围异常，改用默认 100mm×60mm")}");
            if (sane) return (dev.left, dev.top, w, h);
        }
        else
        {
            Log.Info("GetPointerDeviceRects 调用失败，改用默认触控板范围 100mm×60mm");
        }
        return (0f, 0f, 10000f, 6000f);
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
