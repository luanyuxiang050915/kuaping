using System.Runtime.InteropServices;
using Kvm.Core;

namespace Kvm.App;

/// <summary>被控端：把事件用 SendInput 注入本机系统。</summary>
internal sealed class InputInjector : IInputSink
{
    private static readonly int InputSize = Marshal.SizeOf<Native.INPUT>();

    private readonly object _gate = new();
    private readonly Dictionary<ushort, (ushort Scan, bool Extended)> _keysDown = new();
    private readonly bool[] _buttonsDown = new bool[5];
    private int _exitEdge = -1; // -1 = 不检测；否则为 (int)ScreenEdge
    private bool _edgeFired;
    private int _wheelLogged;

    /// <summary>远程控制期间光标碰到设定的「返回边」时触发（笔记本应切回本机）。</summary>
    public event Action? EdgeExitReached;

    public InputInjector()
    {
        int expected = IntPtr.Size == 8 ? 40 : 28;
        if (InputSize != expected)
            Log.Warn($"INPUT 结构大小异常: {InputSize}（期望 {expected}），注入可能无效");
    }

    /// <summary>设置「光标碰到哪条边就通知笔记本切回」；null 关闭。每次调用都会重新武装。</summary>
    public void SetEdgeExit(string? edgeName)
    {
        var e = ScreenEdges.ParseOrNull(edgeName);
        _exitEdge = e is null ? -1 : (int)e.Value;
        _edgeFired = false;
    }

    /// <summary>把台式机光标放到指定屏幕边缘中点（从笔记本穿越过来时的落点，向内缩进几像素）。</summary>
    public void PlaceCursorAtEdge(string edgeName)
    {
        if (!ScreenEdges.TryParse(edgeName, out var edge)) return;
        int w = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        int h = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        var (x, y) = ScreenEdges.InsetPoint(edge, w, h);
        Native.SetCursorPos(x, y);
        _edgeFired = false;
    }

    public void Key(in KeyEvent e)
    {
        lock (_gate)
        {
            var input = MakeKey(e.Vk, e.Scan, e.Extended, e.Down);
            Send(input);
            if (e.Down) _keysDown[e.Vk] = (e.Scan, e.Extended);
            else _keysDown.Remove(e.Vk);
        }
    }

    public void MouseMove(short dx, short dy)
    {
        bool fire = false;
        lock (_gate)
        {
            var input = new Native.INPUT { type = Native.INPUT_MOUSE };
            input.U.mi.dx = dx;
            input.U.mi.dy = dy;
            input.U.mi.dwFlags = Native.MOUSEEVENTF_MOVE;
            Send(input);

            if (_exitEdge >= 0 && !_edgeFired &&
                Native.GetCursorPos(out var p) &&
                ScreenEdges.IsAtEdge((ScreenEdge)_exitEdge, p.X, p.Y,
                    Native.GetSystemMetrics(Native.SM_CXSCREEN), Native.GetSystemMetrics(Native.SM_CYSCREEN)))
            {
                _edgeFired = true;
                fire = true;
            }
        }
        if (fire)
        {
            try { EdgeExitReached?.Invoke(); } catch { }
        }
    }

    public void MouseButton(MouseButtonId button, bool down)
    {
        lock (_gate)
        {
            if (!TryMakeButton(button, down, out var input)) return;
            Send(input);
            _buttonsDown[(int)button] = down;
        }
    }

    public void MouseWheel(short delta, bool horizontal)
    {
        lock (_gate)
        {
            var input = new Native.INPUT { type = Native.INPUT_MOUSE };
            input.U.mi.dwFlags = horizontal ? Native.MOUSEEVENTF_HWHEEL : Native.MOUSEEVENTF_WHEEL;
            input.U.mi.mouseData = unchecked((uint)(int)delta);
            Send(input);
            if (_wheelLogged < 15)
            {
                _wheelLogged++;
                Log.Info($"注入滚轮#{_wheelLogged}: delta={delta} 横向={horizontal}");
            }
        }
    }

    /// <summary>补发所有按下键和鼠标键的抬起，断线/退出时调用，避免卡键。</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            var list = new List<Native.INPUT>(_keysDown.Count + 5);
            foreach (var kv in _keysDown)
                list.Add(MakeKey(kv.Key, kv.Value.Scan, kv.Value.Extended, down: false));
            _keysDown.Clear();

            for (int i = 0; i < 5; i++)
            {
                if (!_buttonsDown[i]) continue;
                _buttonsDown[i] = false;
                if (TryMakeButton((MouseButtonId)i, down: false, out var input)) list.Add(input);
            }

            if (list.Count > 0) Send(list.ToArray());
        }
    }

    private static Native.INPUT MakeKey(ushort vk, ushort scan, bool extended, bool down)
    {
        var input = new Native.INPUT { type = Native.INPUT_KEYBOARD };
        input.U.ki.wVk = vk;
        input.U.ki.wScan = scan;
        uint flags = 0;
        if (extended) flags |= Native.KEYEVENTF_EXTENDEDKEY;
        if (!down) flags |= Native.KEYEVENTF_KEYUP;
        if (vk == 0) flags |= Native.KEYEVENTF_SCANCODE; // 未知虚拟键时退化为纯扫描码
        input.U.ki.dwFlags = flags;
        return input;
    }

    private static bool TryMakeButton(MouseButtonId button, bool down, out Native.INPUT input)
    {
        input = new Native.INPUT { type = Native.INPUT_MOUSE };
        uint flags;
        switch (button)
        {
            case MouseButtonId.Left:
                flags = down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP;
                break;
            case MouseButtonId.Right:
                flags = down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP;
                break;
            case MouseButtonId.Middle:
                flags = down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP;
                break;
            case MouseButtonId.X1:
                flags = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP;
                input.U.mi.mouseData = 1;
                break;
            case MouseButtonId.X2:
                flags = down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP;
                input.U.mi.mouseData = 2;
                break;
            default:
                return false;
        }
        input.U.mi.dwFlags = flags;
        return true;
    }

    private static void Send(params Native.INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        uint sent = Native.SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent != inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();
            Log.Warn($"SendInput 仅注入 {sent}/{inputs.Length}，错误码 {err}");
        }
    }
}
