using System.Reflection;

namespace Kvm.App;

/// <summary>程序版本号（来自 csproj 的 InformationalVersion，发布正式版时改一处即可）。</summary>
internal static class AppInfo
{
    public static string Version { get; } = Resolve();

    private static string Resolve()
    {
        try
        {
            var attr = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            var v = attr?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(v))
            {
                int plus = v.IndexOf('+'); // 去掉 SDK 自动追加的 +commit 后缀
                return plus > 0 ? v[..plus] : v;
            }
            var ver = typeof(AppInfo).Assembly.GetName().Version;
            return ver is null ? "0.0.0" : $"{ver.Major}.{ver.Minor}.{ver.Build}";
        }
        catch
        {
            return "0.0.0";
        }
    }
}
