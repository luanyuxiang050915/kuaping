namespace Kvm.Core;

/// <summary>
/// 接收端文件落盘：按 FileBegin / FileChunk / FileEnd 的顺序流式写入磁盘。
/// 文件名做净化与重名处理，先写 .part 临时文件，字节数校验一致后再改成正式文件名；中断则删除半成品。
/// </summary>
public sealed class FileReceiver : IDisposable
{
    public const int ChunkSize = 256 * 1024;
    public const long MaxFileSize = 16L * 1024 * 1024 * 1024;

    private readonly string _directory;
    private FileStream? _stream;
    private string? _tempPath;
    private string? _finalPath;
    private long _expected;
    private long _received;
    private bool _discard;

    /// <summary>文件完整接收后触发，参数是最终保存路径。</summary>
    public event Action<string>? FileCompleted;

    public string DirectoryPath => _directory;
    public bool IsReceiving => _stream is not null;

    public FileReceiver(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory!;
        System.IO.Directory.CreateDirectory(_directory);
    }

    /// <summary>默认保存到 下载\LaptopKvm。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LaptopKvm");

    public void Begin(string name, long size)
    {
        Abort();
        _discard = size < 0 || size > MaxFileSize;
        _expected = size;
        _received = 0;
        if (_discard) return;

        System.IO.Directory.CreateDirectory(_directory);
        _finalPath = UniquePath(_directory, SanitizeName(name));
        _tempPath = _finalPath + ".part";
        _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSize);
    }

    public void Chunk(ReadOnlySpan<byte> data)
    {
        if (_stream is null || _discard) return;
        if (_received + data.Length > _expected)
        {
            Abort(); // 收到的数据比声明的还长，放弃该文件
            return;
        }
        _stream.Write(data);
        _received += data.Length;
    }

    public void End()
    {
        var stream = _stream;
        _stream = null;
        if (stream is null)
        {
            _discard = false;
            return;
        }
        try { stream.Dispose(); } catch { }

        if (_discard || _received != _expected || _tempPath is null || _finalPath is null)
        {
            if (_tempPath is not null) TryDelete(_tempPath);
            _tempPath = null;
            _finalPath = null;
            _discard = false;
            return;
        }

        var temp = _tempPath;
        var final = _finalPath;
        _tempPath = null;
        _finalPath = null;
        try
        {
            File.Move(temp, final, overwrite: false);
        }
        catch
        {
            TryDelete(temp);
            return;
        }
        try { FileCompleted?.Invoke(final); } catch { }
    }

    public void Abort()
    {
        var stream = _stream;
        _stream = null;
        try { stream?.Dispose(); } catch { }
        if (_tempPath is not null) TryDelete(_tempPath);
        _tempPath = null;
        _finalPath = null;
        _discard = false;
        _received = 0;
        _expected = 0;
    }

    /// <summary>去掉路径分隔符与非法字符，只保留文件名。</summary>
    public static string SanitizeName(string? name)
    {
        var raw = name ?? "";
        int slash = raw.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0) raw = raw[(slash + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var clean = new string(chars).Trim().TrimEnd('.');
        if (clean.Length == 0 || clean is "." or "..") clean = "file";
        if (clean.Length > 120)
        {
            string ext = Path.GetExtension(clean);
            if (ext.Length > 20) ext = "";
            clean = clean[..(120 - ext.Length)] + ext;
        }
        return clean;
    }

    public static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path) && !File.Exists(path + ".part")) return path;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !File.Exists(candidate + ".part")) return candidate;
        }
        return Path.Combine(directory, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose() => Abort();
}
