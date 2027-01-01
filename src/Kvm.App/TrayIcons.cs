using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Kvm.App;

internal static class TrayIcons
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon Create(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 3, 3, 26, 26);
            using var pen = new Pen(Color.FromArgb(245, 250, 250, 250), 3.2f);
            g.DrawEllipse(pen, 3, 3, 26, 26);
        }

        IntPtr h = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(h);
        }
    }

    public static readonly Color Blue = Color.FromArgb(0x2F, 0x7D, 0xD1);
    public static readonly Color Green = Color.FromArgb(0x2E, 0x9E, 0x5B);
    public static readonly Color Red = Color.FromArgb(0xD9, 0x3A, 0x3A);
    public static readonly Color Gray = Color.FromArgb(0x8A, 0x8A, 0x8A);
}
