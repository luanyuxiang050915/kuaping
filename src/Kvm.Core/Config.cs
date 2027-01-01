using System.Text.Json;

namespace Kvm.Core;

public sealed class KvmConfig
{
    /// <summary>"none" | "desktop" | "laptop"</summary>
    public string Role { get; set; } = "none";

    public int TcpPort { get; set; } = 45871;
    public int UdpPort { get; set; } = 45870;
    public string Hotkey { get; set; } = "Ctrl+Alt+F12";
    public string MachineName { get; set; } = Environment.MachineName;

    // 共享密钥（配对成功后两端各自保存）
    public byte[]? PairKey { get; set; }

    // 被控端：当前有效的配对码
    public byte[]? PairSalt { get; set; }
    public string? PairPin { get; set; }
    public DateTime? PairPinExpiresUtc { get; set; }

    // 控制端：上次连接的台式机
    public string? PeerAddress { get; set; }
    public int PeerPort { get; set; } = 45871;
    public string? PeerName { get; set; }

    // 剪贴板同步开关（两端各自生效）
    public bool ClipboardSync { get; set; } = true;

    // 复制文件时自动同步到对端（存到 下载\LaptopKvm）
    public bool FileAutoSync { get; set; } = true;

    // 屏幕边缘穿越：开关 + 笔记本触发边 + 台式机返回边（top / bottom / left / right）
    public bool EdgeSwitch { get; set; } = true;
    public string LaptopEdge { get; set; } = "top";
    public string DesktopEdge { get; set; } = "bottom";

    // 触控板手势：滚动灵敏度倍数；自然滚动（内容跟手）默认关，可在托盘菜单切换
    public double TouchpadScrollGain { get; set; } = 1.0;
    public bool TouchpadNaturalScroll { get; set; }

    // 双指捏合/张开 → Ctrl+滚轮 缩放；觉得容易误触发可在托盘菜单关掉
    public bool TouchpadPinchZoom { get; set; } = true;
}

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public string Directory { get; }
    public string FilePath { get; }

    public ConfigStore(string? directory = null)
    {
        Directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LaptopKvm");
        System.IO.Directory.CreateDirectory(Directory);
        FilePath = Path.Combine(Directory, "config.json");
    }

    public KvmConfig Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new KvmConfig();
            return JsonSerializer.Deserialize<KvmConfig>(File.ReadAllText(FilePath)) ?? new KvmConfig();
        }
        catch
        {
            return new KvmConfig();
        }
    }

    public void Save(KvmConfig cfg)
    {
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Options));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
