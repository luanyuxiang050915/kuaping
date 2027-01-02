using System.Runtime.InteropServices;
using Kvm.Core;

namespace Kvm.App;

/// <summary>
/// 控制端：常驻低级键盘/鼠标钩子。
/// 本机模式下只识别热键，其余事件原样放行；远程模式下吞掉全部键鼠事件并上抛。
/// 鼠标位移用「锚点归中」：每次算出相对锚点的增量后立刻把光标拉回锚点，光标永远不会碰到屏幕边缘。
/// </summary>
internal sealed class InputCapture : IDisposable
{
    private volatile HotkeyStateMachine _hotkey;
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _kbHook;
    private IntPtr _msHook;
    private Native.HookProc? _kbProc;
    private Native.HookProc? _msProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private volatile bool _remote;
    private volatile bool _disposed;
    private volatile int _anchorX;
    private volatile int _anchorY;
    private volatile int _edgeEnter = -1; // -1 = 不检测；否则为 (int)ScreenEdge
    private int _screenW;
    private int _screenH;
    private int _savedX;
    private int _savedY;
    private bool _cursorHidden;
    private readonly object _cursorLock = new();
    private readonly AutoResetEvent _cursorDone = new(false);

    public event Action? ToggleRequested;
    public event Action? EdgeEnterRequested;
    public event Action<KeyEvent>? KeyCaptured;
    public event Action<short, short>? MoveCaptured;
    public event Action<MouseButtonId, bool>? ButtonCaptured;
    public event Action<short, bool>? WheelCaptured;
    public event Action<string>? Failed;

    public bool IsRemote => _remote;

    public InputCapture(HotkeyStateMachine hotkey)
    {
        _hotkey = hotkey;
    }

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(HookThread)
        {
            IsBackground = true,
            Name = "KvmHook",
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
        _ready.Wait(3000);
    }

    public void UpdateHotkey(HotkeyDef def) => _hotkey = new HotkeyStateMachine(def);

    /// <summary>本机模式下检测「光标顶到哪条边就进入远程控制」；null 表示关闭。</summary>
    public void SetEdgeEnter(string? edgeName)
    {
        var e = ScreenEdges.ParseOrNull(edgeName);
        _edgeEnter = e is null ? -1 : (int)e.Value;
    }

    // 退出远程时：光标先回到进入前的位置（仅贴着触发边才内缩），再恢复显示，避免看到光标闪到屏幕中心

    /// <summary>进入远程控制前保存的本机光标位置（虚拟屏坐标）。</summary>
    public (int X, int Y) SavedCursor => (_savedX, _savedY);

    /// <summary>进入远程控制前光标在主屏上的横向比例 0..1（用于把台式机光标放到对应的等比例位置）。</summary>
    public float SavedXRatio()
    {
        int w = _screenW > 1 ? _screenW : Native.GetSystemMetrics(Native.SM_CXSCREEN);
        if (w <= 1) return 0.5f;
        return Math.Clamp(_savedX / (float)(w - 1), 0f, 1f);
    }

    /// <summary>
    /// 退出远程时最终要落的光标位置。
    /// ratio >= 0：按台式机离开时的沿边比例，等比例落到笔记本触发边的对应位置（台式机从左边出去 → 笔记本也落左边）；
    /// ratio &lt; 0：回到进入前保存的位置（热键退出、老版本对端等没有比例信息的情况）；贴触发边时沿该轴向内缩 inset 像素。
    /// </summary>
    private (int X, int Y) ExitPoint(string? edgeName, float ratio, int inset = 32)
    {
        int w = _screenW > 1 ? _screenW : Native.GetSystemMetrics(Native.SM_CXSCREEN);
        int h = _screenH > 1 ? _screenH : Native.GetSystemMetrics(Native.SM_CYSCREEN);
        if (ratio >= 0f && ScreenEdges.TryParse(edgeName, out var edge))
            return ScreenEdges.InsetPointAt(edge, w, h, ratio, inset);

        int x = _savedX, y = _savedY;
        if (ScreenEdges.TryParse(edgeName, out edge))
        {
            switch (edge)
            {
                case ScreenEdge.Top: if (y <= 1) y = Math.Min(inset, Math.Max(0, h - 1)); break;
                case ScreenEdge.Bottom: if (y >= h - 2) y = Math.Max(0, h - 1 - inset); break;
                case ScreenEdge.Left: if (x <= 1) x = Math.Min(inset, Math.Max(0, w - 1)); break;
                case ScreenEdge.Right: if (x >= w - 2) x = Math.Max(0, w - 1 - inset); break;
            }
        }
        return (x, y);
    }

    /// <summary>
    /// 切换远程/本机模式。
    /// 进入：先隐藏光标，再把光标挪到屏幕中心锚点（否则本机模式会看到光标跳到中心）；
    /// 退出（exitEdgeName 为触发边，exitRatio >= 0 为台式机离开时的沿边比例）：
    /// 先把光标归位/按比例落位，再恢复显示（否则会看到光标在中心闪一下）。
    /// 光标位置与 _remote 的修改都在 _cursorLock 里，钩子线程的「归中」也要拿同一把锁并复查 _remote，
    /// 避免退出瞬间钩子线程把刚归位的光标又拉回中心。
    /// </summary>
    public void SetRemoteMode(bool on, string? exitEdgeName = null, float exitRatio = -1f)
    {
        if (on == _remote) return;

        if (on)
        {
            _screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            _screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
            _anchorX = _screenW / 2;
            _anchorY = _screenH / 2;
            Native.GetCursorPos(out var cur);
            _savedX = cur.X;
            _savedY = cur.Y;
            PostCursorVisibility(true, wait: true);
            lock (_cursorLock)
            {
                _remote = true;
                Native.SetCursorPos(_anchorX, _anchorY);
            }
            ReleaseLocalModifiers();
        }
        else
        {
            var (x, y) = ExitPoint(exitEdgeName, exitRatio);
            lock (_cursorLock)
            {
                _remote = false;
                Native.SetCursorPos(x, y);
            }
            PostCursorVisibility(false);
            Log.Info(exitRatio >= 0f
                ? $"笔记本光标已按比例放到{exitEdgeName}边内侧: ({x},{y})，台式机离开比例 {exitRatio:0.000}"
                : $"笔记本光标恢复到进入前位置: ({x},{y})（进入前 ({_savedX},{_savedY})）");
        }
    }

    /// <summary>光标的显示/隐藏必须在安装钩子的线程上成对调用，否则计数不归零。wait=true 时等到钩子线程处理完再返回。</summary>
    private void PostCursorVisibility(bool hide, bool wait = false)
    {
        if (_threadId != 0 && _threadId != Native.GetCurrentThreadId())
        {
            if (wait) _cursorDone.Reset();
            Native.PostThreadMessage(_threadId, Native.WM_KVM_CURSOR, (IntPtr)(hide ? 1 : 0), IntPtr.Zero);
            if (wait) _cursorDone.WaitOne(200);
        }
        else
        {
            SetCursorHidden(hide);
        }
    }

    private void HookThread()
    {
        _threadId = Native.GetCurrentThreadId();
        _screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        _screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        _kbProc = KeyboardProc;
        _msProc = MouseProc;

        IntPtr hMod = Native.GetModuleHandle(null);
        _kbHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbProc, hMod, 0);
        _msHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _msProc, hMod, 0);
        if (_kbHook == IntPtr.Zero || _msHook == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            Log.Error($"安装全局钩子失败，错误码 {err}");
            Failed?.Invoke($"安装全局钩子失败（错误码 {err}），可能被安全软件拦截");
        }
        _ready.Set();

        while (true)
        {
            int r = Native.GetMessage(out Native.MSG msg, IntPtr.Zero, 0, 0);
            if (r <= 0) break;

            if (msg.message == Native.WM_KVM_CURSOR && msg.hwnd == IntPtr.Zero)
            {
                SetCursorHidden(msg.wParam != UIntPtr.Zero);
                _cursorDone.Set();
                continue;
            }

            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }

        if (_kbHook != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_kbHook);
            _kbHook = IntPtr.Zero;
        }
        if (_msHook != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_msHook);
            _msHook = IntPtr.Zero;
        }
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & Native.LLKHF_INJECTED) == 0) // 自己注入的事件（如释放修饰键）直接放行
            {
                int msg = unchecked((int)wParam.ToInt64());
                bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;

                bool handled = _hotkey.Process(info.vkCode, down, out bool toggled);
                if (toggled)
                {
                    try { ToggleRequested?.Invoke(); } catch (Exception ex) { Log.Error("热键回调异常", ex); }
                    return (IntPtr)1;
                }
                if (handled) return (IntPtr)1;

                if (_remote)
                {
                    var e = new KeyEvent(down, (info.flags & Native.LLKHF_EXTENDED) != 0,
                        (ushort)info.vkCode, (ushort)info.scanCode);
                    try { KeyCaptured?.Invoke(e); } catch { }
                    return (IntPtr)1;
                }
            }
        }
        return Native.CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            int msg = unchecked((int)wParam.ToInt64());

            if (_remote)
            {
                bool injected = (info.flags & Native.LLMHF_INJECTED) != 0;

                // 触控板手势已由 TouchpadOverlay + 手势引擎处理时，若钩子还看到同一手势合成的滚轮/右键/中键就吞掉，避免重复。
                // 滚轮不看注入标志（窗口兜底路径与钩子可能同时看到同一个滚轮）；左键不吞：单指轻触/按压仍由系统正常合成左键。
                if (TouchpadActivity.IsRecent(300) &&
                    (msg == Native.WM_MOUSEWHEEL || msg == Native.WM_MOUSEHWHEEL ||
                     (injected && (msg == Native.WM_RBUTTONDOWN || msg == Native.WM_RBUTTONUP ||
                                   msg == Native.WM_MBUTTONDOWN || msg == Native.WM_MBUTTONUP))))
                    return (IntPtr)1;

                // 远程模式下连「注入」的鼠标事件也一并接管（系统/触控板合成的滚轮、点击带 LLMHF_INJECTED 标记）。
                // 控制端自身从不注入鼠标事件（只有进入远程模式时注入修饰键抬起），因此不存在回环。
                switch (msg)
                {
                    case Native.WM_MOUSEMOVE:
                    {
                        int dx = info.pt.X - _anchorX;
                        int dy = info.pt.Y - _anchorY;
                        if (dx != 0 || dy != 0)
                        {
                            try
                            {
                                MoveCaptured?.Invoke(
                                    (short)Math.Clamp(dx, short.MinValue, short.MaxValue),
                                    (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
                            }
                            catch { }
                            lock (_cursorLock)
                            {
                                // 退出远程的瞬间 _remote 已被置 false：此时不能再把光标拉回中心，否则退出后光标会停在屏幕中心
                                if (_remote) Native.SetCursorPos(_anchorX, _anchorY);
                            }
                        }
                        return (IntPtr)1;
                    }
                    case Native.WM_LBUTTONDOWN: RaiseButton(MouseButtonId.Left, true); return (IntPtr)1;
                    case Native.WM_LBUTTONUP: RaiseButton(MouseButtonId.Left, false); return (IntPtr)1;
                    case Native.WM_RBUTTONDOWN: RaiseButton(MouseButtonId.Right, true); return (IntPtr)1;
                    case Native.WM_RBUTTONUP: RaiseButton(MouseButtonId.Right, false); return (IntPtr)1;
                    case Native.WM_MBUTTONDOWN: RaiseButton(MouseButtonId.Middle, true); return (IntPtr)1;
                    case Native.WM_MBUTTONUP: RaiseButton(MouseButtonId.Middle, false); return (IntPtr)1;
                    case Native.WM_XBUTTONDOWN:
                        RaiseButton((info.mouseData >> 16) == 1 ? MouseButtonId.X1 : MouseButtonId.X2, true);
                        return (IntPtr)1;
                    case Native.WM_XBUTTONUP:
                        RaiseButton((info.mouseData >> 16) == 1 ? MouseButtonId.X1 : MouseButtonId.X2, false);
                        return (IntPtr)1;
                    case Native.WM_MOUSEWHEEL:
                        RaiseWheel(unchecked((short)(info.mouseData >> 16)), false);
                        return (IntPtr)1;
                    case Native.WM_MOUSEHWHEEL:
                        RaiseWheel(unchecked((short)(info.mouseData >> 16)), true);
                        return (IntPtr)1;
                }
            }
            else
            {
                // 本机模式：光标顶到设定边缘（默认屏幕上边缘）时进入远程控制
                int edge = _edgeEnter;
                if (edge >= 0 && msg == Native.WM_MOUSEMOVE &&
                    ScreenEdges.IsAtEdge((ScreenEdge)edge, info.pt.X, info.pt.Y, _screenW, _screenH))
                {
                    try { EdgeEnterRequested?.Invoke(); } catch { }
                    return (IntPtr)1;
                }
            }
        }
        return Native.CallNextHookEx(_msHook, nCode, wParam, lParam);
    }

    private void RaiseButton(MouseButtonId button, bool down)
    {
        if (_remote) TouchpadActivity.MarkButton();
        try { ButtonCaptured?.Invoke(button, down); } catch { }
    }

    private void RaiseWheel(short delta, bool horizontal)
    {
        try { WheelCaptured?.Invoke(delta, horizontal); } catch { }
    }

    /// <summary>进入远程模式时，把本地仍处于按下状态的修饰键补发抬起，避免切回后本机 Ctrl/Alt 卡住。</summary>
    private void ReleaseLocalModifiers()
    {
        ushort[] mods = { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C };
        var inputs = new Native.INPUT[mods.Length];
        for (int i = 0; i < mods.Length; i++)
        {
            inputs[i] = new Native.INPUT { type = Native.INPUT_KEYBOARD };
            inputs[i].U.ki.wVk = mods[i];
            inputs[i].U.ki.dwFlags = Native.KEYEVENTF_KEYUP;
        }
        Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
    }

    private void SetCursorHidden(bool hide)
    {
        if (hide == _cursorHidden) return;
        if (hide)
        {
            for (int i = 0; i < 8 && Native.ShowCursor(false) >= 0; i++) { }
        }
        else
        {
            for (int i = 0; i < 8 && Native.ShowCursor(true) < 0; i++) { }
        }
        _cursorHidden = hide;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { SetRemoteMode(false); } catch { }
        if (_threadId != 0) Native.PostThreadMessage(_threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _thread?.Join(2000); } catch { }
        try { _ready.Dispose(); } catch { }
        try { _cursorDone.Dispose(); } catch { }
    }
}
