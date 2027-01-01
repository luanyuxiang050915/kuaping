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
