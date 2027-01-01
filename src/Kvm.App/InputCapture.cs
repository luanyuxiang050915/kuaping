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
    private int _savedX;
    private int _savedY;
    private bool _cursorHidden;

    public event Action? ToggleRequested;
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

    public void SetRemoteMode(bool on)
    {
        if (on == _remote) return;

        if (on)
        {
            _anchorX = Native.GetSystemMetrics(Native.SM_CXSCREEN) / 2;
            _anchorY = Native.GetSystemMetrics(Native.SM_CYSCREEN) / 2;
            Native.GetCursorPos(out var cur);
            _savedX = cur.X;
            _savedY = cur.Y;
            Native.SetCursorPos(_anchorX, _anchorY);
            _remote = true;
            PostCursorVisibility(true);
            ReleaseLocalModifiers();
        }
        else
        {
            _remote = false;
            PostCursorVisibility(false);
            Native.SetCursorPos(_savedX, _savedY);
        }
    }

    /// <summary>光标的显示/隐藏必须在安装钩子的线程上成对调用，否则计数不归零。</summary>
    private void PostCursorVisibility(bool hide)
    {
        if (_threadId != 0 && _threadId != Native.GetCurrentThreadId())
        {
            Native.PostThreadMessage(_threadId, Native.WM_KVM_CURSOR, (IntPtr)(hide ? 1 : 0), IntPtr.Zero);
        }
        else
        {
            SetCursorHidden(hide);
        }
    }

    private void HookThread()
    {
        _threadId = Native.GetCurrentThreadId();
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
        if (nCode >= 0 && _remote)
        {
            var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            // 远程模式下连「注入」的鼠标事件也一并接管：
            // 触控板的双指滚动、双指缩放（Ctrl+滚轮）、双指轻触（右键）、三指轻触（中键）
            // 都由系统触控板栈合成为带 LLMHF_INJECTED 标记的鼠标事件，不接管就会在笔记本本地生效。
            // 控制端自身从不注入鼠标事件（只有进入远程模式时注入修饰键抬起），因此不存在回环。
            {
                int msg = unchecked((int)wParam.ToInt64());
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
                            Native.SetCursorPos(_anchorX, _anchorY);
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
        }
        return Native.CallNextHookEx(_msHook, nCode, wParam, lParam);
    }

    private void RaiseButton(MouseButtonId button, bool down)
    {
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
    }
}
