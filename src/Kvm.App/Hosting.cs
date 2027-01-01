using System.Diagnostics;
using System.Security.Principal;

namespace Kvm.App;

internal sealed class StartupOptions
{
    public string? Role { get; private set; }
    public bool NoElevate { get; private set; }
    public bool ShowPinOnStart { get; private set; }
    public bool ResetRole { get; private set; }
    public bool SelfTest { get; private set; }
    public string? DataDir { get; private set; }

    public static StartupOptions Parse(string[] args)
    {
        var o = new StartupOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--role":
                    if (i + 1 < args.Length) o.Role = args[++i].ToLowerInvariant();
                    break;
                case "--no-elevate":
                    o.NoElevate = true;
                    break;
                case "--show-pin":
                    o.ShowPinOnStart = true;
                    break;
                case "--reset-role":
                    o.ResetRole = true;
                    break;
                case "--self-test":
                    o.SelfTest = true;
                    break;
                case "--data-dir":
                    if (i + 1 < args.Length) o.DataDir = args[++i];
                    break;
            }
        }
        if (o.Role != "desktop" && o.Role != "laptop") o.Role = null;
        return o;
    }
}

internal static class Elevation
{
    public static bool IsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>以管理员身份重新拉起自己；用户取消 UAC 时返回 false。</summary>
    public static bool TryRelaunchElevated(string[] args)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(" ", args.Select(Quote)),
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Quote(string a) => a.Length == 0 || a.Contains(' ') ? "\"" + a + "\"" : a;
}

internal static class ProcessRunner
{
    public static (int Code, string Output) Run(string file, string[] args, int timeoutMs = 8000)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {file}");
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(); } catch { }
            return (-1, $"{file} 执行超时");
        }
        return (p.ExitCode, stdout + stderr);
    }
}

/// <summary>开机自启：用任务计划的最高权限项，避免每次登录弹 UAC。</summary>
internal static class AutoStart
{
    private const string TaskName = "LaptopKvm";

    public static bool IsEnabled()
    {
        try { return ProcessRunner.Run("schtasks", new[] { "/Query", "/TN", TaskName }).Code == 0; }
        catch { return false; }
    }

    public static bool Enable(string exePath, string role, out string error)
    {
        var command = $"\"{exePath}\" --role {role}";
        var r = ProcessRunner.Run("schtasks", new[] { "/Create", "/TN", TaskName, "/TR", command, "/SC", "ONLOGON", "/RL", "HIGHEST", "/F" });
        error = r.Code == 0 ? "" : r.Output.Trim();
        return r.Code == 0;
    }

    public static bool Disable(out string error)
    {
        var r = ProcessRunner.Run("schtasks", new[] { "/Delete", "/TN", TaskName, "/F" });
        error = r.Code == 0 ? "" : r.Output.Trim();
        return r.Code == 0;
    }
}

/// <summary>
/// 被控端以管理员启动时，为自身放行入站 TCP/UDP，省得用户被 Windows 防火墙弹窗挡住。
/// 规则只针对本程序路径，重复启动不会重复添加。
/// </summary>
internal static class Firewall
{
    private static readonly (string Name, string Protocol)[] Rules =
    {
        ("LaptopKvm-TCP", "TCP"),
        ("LaptopKvm-UDP", "UDP"),
    };

    public static void EnsureDesktopRules()
    {
        try
        {
            if (!Elevation.IsAdmin()) return;
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            foreach (var (name, protocol) in Rules)
            {
                var exists = ProcessRunner.Run("netsh", new[] { "advfirewall", "firewall", "show", "rule", $"name={name}" });
                if (exists.Code == 0) continue;

                var add = ProcessRunner.Run("netsh", new[]
                {
                    "advfirewall", "firewall", "add", "rule",
                    $"name={name}", "dir=in", "action=allow",
                    $"program={exe}", $"protocol={protocol}", "profile=any", "enable=yes",
                });
                Log.Info(add.Code == 0 ? $"已添加防火墙规则 {name}" : $"添加防火墙规则 {name} 失败: {add.Output.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("防火墙规则检查失败: " + ex.Message);
        }
    }
}
