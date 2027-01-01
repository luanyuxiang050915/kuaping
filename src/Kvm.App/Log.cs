namespace Kvm.App;

internal static class Log
{
    private static readonly object Gate = new();
    private static string? _path;

    public static string LogDirectory { get; private set; } = "";

    public static void Init(string? baseDir = null)
    {
        try
        {
            var root = string.IsNullOrEmpty(baseDir)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LaptopKvm")
                : baseDir!;
            LogDirectory = Path.Combine(root, "logs");
            Directory.CreateDirectory(LogDirectory);
            _path = Path.Combine(LogDirectory, "kvm.log");

            var fi = new FileInfo(_path);
            if (fi.Exists && fi.Length > 2 * 1024 * 1024)
            {
                var old = _path + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(_path, old);
            }
        }
        catch
        {
            _path = null;
        }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex is null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        var path = _path;
        if (path is null) return;
        try
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
