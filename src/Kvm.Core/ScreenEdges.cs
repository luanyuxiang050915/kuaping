namespace Kvm.Core;

/// <summary>屏幕边缘，用于「边缘穿越」切换。</summary>
public enum ScreenEdge
{
    Top = 0,
    Bottom = 1,
    Left = 2,
    Right = 3,
}

/// <summary>屏幕边缘的解析、命中判断与落点计算（纯逻辑，可单测）。</summary>
public static class ScreenEdges
{
    public const int DefaultInset = 6;

    public static bool TryParse(string? name, out ScreenEdge edge)
    {
        switch ((name ?? "").Trim().ToLowerInvariant())
        {
            case "top": edge = ScreenEdge.Top; return true;
            case "bottom": edge = ScreenEdge.Bottom; return true;
            case "left": edge = ScreenEdge.Left; return true;
            case "right": edge = ScreenEdge.Right; return true;
            default: edge = ScreenEdge.Top; return false;
        }
    }

    public static string ToName(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Top => "top",
        ScreenEdge.Bottom => "bottom",
        ScreenEdge.Left => "left",
        _ => "right",
    };

    /// <summary>把配置里的边缘名转成可空枚举；null/空/非法返回 null。</summary>
    public static ScreenEdge? ParseOrNull(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return TryParse(name, out var e) ? e : null;
    }

    /// <summary>光标是否已经顶到指定屏幕边缘（坐标为 0..宽/高-1 的屏幕像素）。</summary>
    public static bool IsAtEdge(ScreenEdge edge, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return false;
        return edge switch
        {
            ScreenEdge.Top => y <= 0,
            ScreenEdge.Bottom => y >= height - 1,
            ScreenEdge.Left => x <= 0,
            ScreenEdge.Right => x >= width - 1,
            _ => false,
        };
    }

    /// <summary>穿越到目标屏幕后，光标落在该边缘中点并向内缩进 inset 像素，避免立刻反向穿越。</summary>
    public static (int X, int Y) InsetPoint(ScreenEdge edge, int width, int height, int inset = DefaultInset)
        => InsetPointAt(edge, width, height, -1f, inset);

    /// <summary>
    /// 穿越到目标屏幕后，光标落在该边缘上，沿边位置按 ratio（0..1，负数 = 中点）等比例取，
    /// 并向内缩进 inset 像素。用于「笔记本光标在左边，穿到台式机也在左边」的等比例映射。
    /// </summary>
    public static (int X, int Y) InsetPointAt(ScreenEdge edge, int width, int height, float ratio, int inset = DefaultInset)
    {
        int maxX = Math.Max(0, width - 1);
        int maxY = Math.Max(0, height - 1);
        float r = ratio < 0f || float.IsNaN(ratio) ? 0.5f : Math.Clamp(ratio, 0f, 1f);
        int px = (int)MathF.Round(r * maxX);
        int py = (int)MathF.Round(r * maxY);
        switch (edge)
        {
            case ScreenEdge.Top: return (px, Math.Min(inset, maxY));
            case ScreenEdge.Bottom: return (px, Math.Max(0, maxY - inset));
            case ScreenEdge.Left: return (Math.Min(inset, maxX), py);
            default: return (Math.Max(0, maxX - inset), py);
        }
    }
}
