using Kvm.Core;

namespace Kvm.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var opts = StartupOptions.Parse(args);
        Log.Init(opts.DataDir);

        if (opts.SelfTest) return SelfTest.Run();

        if (!opts.NoElevate && !Elevation.IsAdmin())
        {
            if (Elevation.TryRelaunchElevated(args)) return 0;
            // 用户拒绝了 UAC：降权继续运行，能控制普通窗口，但控制不了管理员窗口
        }

        var store = new ConfigStore(opts.DataDir);
        var cfg = store.Load();
        if (opts.Role != null) cfg.Role = opts.Role;
        if (opts.ResetRole) cfg.Role = "none";

        if (cfg.Role != "desktop" && cfg.Role != "laptop")
        {
            using var dlg = new RoleDialog();
            if (dlg.ShowDialog() != DialogResult.OK) return 0;
            cfg.Role = dlg.SelectedRole;
            store.Save(cfg);
        }

        Log.Info($"启动 跨屏键鼠 v{AppInfo.Version} role={cfg.Role} elevated={Elevation.IsAdmin()} args=[{string.Join(" ", args)}]");
        var app = new TrayApp(cfg, store, opts);
        if (app.StartupFailed) return 1;
        Application.Run(app);
        return 0;
    }
}
