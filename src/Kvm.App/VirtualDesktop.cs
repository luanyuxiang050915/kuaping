using System.Runtime.InteropServices;

namespace Kvm.App;

/// <summary>
/// Windows 虚拟桌面（任务视图里四指滑动切换的那些桌面）互操作。
/// 用于两件事：① 退出远程时不把「进入前的前台窗口」重新激活（否则 Windows 会把整个虚拟桌面切回去）；
/// ② 触控板手势窗口跟随当前虚拟桌面（否则切到别的桌面后手势窗口不在当前桌面，收不到 WM_POINTER）。
/// 接口不可用时全部保守退化（视为在当前桌面 / 不移动），不影响旧行为。
/// </summary>
internal static class VirtualDesktop
{
    [ComImport]
    [Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A")]
    private class VirtualDesktopManagerClass
    {
    }

    [ComImport]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private static IVirtualDesktopManager? _manager;
    private static bool _init;

    /// <summary>接口是否可用（COM 能否实例化 IVirtualDesktopManager）。</summary>
    public static bool IsAvailable => Manager() is not null;

    private static IVirtualDesktopManager? Manager()
    {
        if (_init) return _manager;
        _init = true;
        try
        {
            _manager = (IVirtualDesktopManager)new VirtualDesktopManagerClass();
        }
        catch (Exception ex)
        {
            Log.Warn("虚拟桌面接口不可用: " + ex.Message);
            _manager = null;
        }
        return _manager;
    }

    /// <summary>窗口是否在当前显示的虚拟桌面上；接口不可用时保守返回 true。</summary>
    public static bool IsWindowOnCurrentDesktop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return true;
        var m = Manager();
        if (m is null) return true;
        try
        {
            if (m.IsWindowOnCurrentVirtualDesktop(hwnd, out int on) != 0) return true;
            return on != 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>把窗口移到当前虚拟桌面（当前桌面以当前前台窗口所在的桌面为准）。成功返回 true。</summary>
    public static bool MoveToCurrentDesktop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var m = Manager();
        if (m is null) return false;
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == hwnd) return false;
            if (m.GetWindowDesktopId(fg, out Guid id) != 0) return false;
            return m.MoveWindowToDesktop(hwnd, ref id) == 0;
        }
        catch
        {
            return false;
        }
    }
}
