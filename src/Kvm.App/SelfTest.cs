using System.Runtime.InteropServices;

namespace Kvm.App;

/// <summary>
/// 自检：验证注入通道和全局钩子是否可用。--self-test 运行，结果写入日志目录的 selftest.txt。
/// </summary>
internal static class SelfTest
{
    public static int Run()
    {
        var lines = new List<string>();
        bool ok = true;

        void Check(string name, bool pass, string detail = "")
        {
            lines.Add($"{(pass ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  (" + detail + ")" : "")}");
            if (!pass) ok = false;
        }

        bool admin = Elevation.IsAdmin();
        Check("管理员权限", admin, admin ? "已提权" : "降权运行：无法控制系统级窗口和 UAC 窗口");

        var fileVer = typeof(AppInfo).Assembly.GetName().Version;
        Check("程序版本", AppInfo.Version != "0.0.0", $"跨屏键鼠 v{AppInfo.Version}（文件版本 {fileVer?.ToString(3) ?? "?"}）");

        bool vd = VirtualDesktop.IsAvailable;
        Check("虚拟桌面接口", vd, vd ? "IVirtualDesktopManager 可用" : "不可用：退出远程时不切回旧桌面的保护会退化为旧行为");

        int size = Marshal.SizeOf<Native.INPUT>();
        int expected = IntPtr.Size == 8 ? 40 : 28;
        Check("INPUT 结构大小", size == expected, $"{size} 字节，期望 {expected}");

        // 零位移鼠标移动：不产生可见效果，只验证注入通道可用
        var zero = new Native.INPUT { type = Native.INPUT_MOUSE };
        zero.U.mi.dwFlags = Native.MOUSEEVENTF_MOVE;
        uint sent = Native.SendInput(1, new[] { zero }, size);
        int sendErr = sent == 1 ? 0 : Marshal.GetLastWin32Error();
        Check("SendInput 注入通道", sent == 1, sent == 1 ? "返回 1" : $"返回 {sent}，错误码 {sendErr}");

        // 低级钩子：装上立刻卸掉，只验证签名与权限
        var proc = new Native.HookProc((n, w, l) => Native.CallNextHookEx(IntPtr.Zero, n, w, l));
        IntPtr hMod = Native.GetModuleHandle(null);

        IntPtr kb = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, hMod, 0);
        int kbErr = kb == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (kb != IntPtr.Zero) Native.UnhookWindowsHookEx(kb);
        Check("键盘低级钩子", kb != IntPtr.Zero, kb != IntPtr.Zero ? "可安装" : $"错误码 {kbErr}");

        IntPtr ms = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, hMod, 0);
        int msErr = ms == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (ms != IntPtr.Zero) Native.UnhookWindowsHookEx(ms);
        Check("鼠标低级钩子", ms != IntPtr.Zero, ms != IntPtr.Zero ? "可安装" : $"错误码 {msErr}");

        // 剪贴板图片编解码：Bitmap → CF_DIB → Bitmap，验证两端的图片同步链路
        try
        {
            using var src = new Bitmap(16, 12);
            using (var g = Graphics.FromImage(src))
            {
                g.Clear(Color.FromArgb(255, 30, 144, 255));
                g.FillRectangle(Brushes.Orange, 2, 2, 6, 5);
            }
            var dib = ClipboardSync.BitmapToDib(src);
            using var back = ClipboardSync.DibToBitmap(dib);
            bool same = back is not null && back.Width == 16 && back.Height == 12
                        && back.GetPixel(0, 0).ToArgb() == src.GetPixel(0, 0).ToArgb()
                        && back.GetPixel(4, 4).ToArgb() == src.GetPixel(4, 4).ToArgb();
            Check("剪贴板图片 DIB 编解码", same, back is null ? "解码失败" : $"{back.Width}x{back.Height}，{dib.Length} 字节");
        }
        catch (Exception ex)
        {
            Check("剪贴板图片 DIB 编解码", false, ex.Message);
        }

        // 剪贴板监听：注册一个消息窗口并挂上监听器（不读写剪贴板内容，无副作用）
        try
        {
            using var clip = new ClipboardSync(() => true);
            Check("剪贴板监听注册", clip.Handle != IntPtr.Zero, "已注册 WM_CLIPBOARDUPDATE");
        }
        catch (Exception ex)
        {
            Check("剪贴板监听注册", false, ex.Message);
        }

        // 触控板手势 API（Win11）：取到 RegisterTouchpadCapableWindow 才能把多指手势以 WM_POINTER 发给手势窗口
        var (pads, total) = Native.CountTouchpadDevices();
        var reg = Native.TryGetRegisterTouchpadCapable();
        Check("触控板手势 API", reg != null,
            $"Windows build {Environment.OSVersion.Version.Build}，RegisterTouchpadCapableWindow={Native.RegisterTouchpadCapableSource}，" +
            $"指针设备 {total} 个（触控板 {pads} 个）");

        foreach (var line in lines) Log.Info("[自检] " + line);
        try
        {
            var dir = Path.GetDirectoryName(Log.LogDirectory);
            if (!string.IsNullOrEmpty(dir))
                File.WriteAllLines(Path.Combine(dir, "selftest.txt"), lines);
        }
        catch
        {
            // 自检结果写不了文件也不影响退出码
        }
        return ok ? 0 : 1;
    }
}
