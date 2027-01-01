using System.Drawing;
using System.Runtime.InteropServices;
using Kvm.Core;

namespace Kvm.App;

/// <summary>
/// 远程模式下的触控板手势窗口：一个全屏置顶、几乎透明、不抢焦点的分层窗口，盖在光标锚点之上。
/// 通过 RegisterTouchpadCapableWindow（user32 序号 2689，Win11+）把自己注册为「支持触控板」的窗口后，
/// 系统会把触控板双指手势以 WM_POINTER 消息直接发给本窗口（而不是交给 ninput.dll 转成滚轮），
/// 由 TouchpadGestureEngine 识别成滚动 / 缩放 / 轻触 / 三指滑动后转发给台式机。
/// 只处理 PT_TOUCHPAD 指针，并且不把 WM_POINTER 交给 DefWindowProc（否则系统又会生成滚轮，造成重复）。
/// </summary>
internal sealed class TouchpadOverlay : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly TouchpadGestureEngine _engine;
    private readonly Dictionary<uint, TouchpadPoint> _contacts = new();
    private readonly Dictionary<uint, (float X0, float Y0, float W, float H)> _ranges = new();
    private readonly Native.RegisterTouchpadCapableDelegate? _register;
    private readonly bool _supported;
    private bool _active;
    private long _pointerMessages;

    /// <summary>手势回调（UI 线程）：滚动 / 缩放 / 三指滑动 / 多指轻触。</summary>
    public event Action<TouchpadGesture>? Gesture;

    public long PointerMessageCount => Interlocked.Read(ref _pointerMessages);
    public bool IsSupported => _supported;

    public TouchpadOverlay(TouchpadGestureEngine engine)
    {
        _engine = engine;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        Opacity = 0.01; // 分层窗口 alpha≈2/255：肉眼不可见，但非 0 仍参与命中测试
        Bounds = SystemInformation.VirtualScreen;

        _register = Native.TryGetRegisterTouchpadCapable();
        _supported = _register != null;
        Log.Info(_supported
            ? "触控板手势窗口：RegisterTouchpadCapableWindow 可用"
            : "触控板手势窗口：当前系统没有 RegisterTouchpadCapableWindow，退回鼠标钩子转发滚轮");
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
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
                if (!_supported) return;
                Bounds = SystemInformation.VirtualScreen;
                Show();
                if (!_register!(Handle, true))
                    Log.Warn($"注册触控板窗口失败，错误码 {Marshal.GetLastWin32Error()}");
                else
                    Log.Info("已注册为触控板手势窗口");
            }
            else
            {
                ResetContacts();
                if (_supported && IsHandleCreated)
                {
                    try { _register!(Handle, false); } catch { }
                }
                Hide();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("切换触控板手势窗口失败: " + ex.Message);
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
        }
        base.WndProc(ref m);
    }

    private void HandlePointer(int msg, IntPtr wParam)
    {
        try
        {
            uint pointerId = (uint)((long)wParam & 0xFFFF);
            if (!Native.GetPointerInfo(pointerId, out var info)) return;
            if (info.pointerType != Native.PT_TOUCHPAD) return;

            TouchpadActivity.Mark();
            Interlocked.Increment(ref _pointerMessages);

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
            for (int i = 0; i < events.Count; i++)
            {
                try { Gesture?.Invoke(events[i]); }
                catch (Exception ex) { Log.Error("触控板手势处理异常", ex); }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("处理触控板指针消息失败: " + ex.Message);
        }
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
