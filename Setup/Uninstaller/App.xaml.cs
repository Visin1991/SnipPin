using System;
using System.IO;
using System.Linq;
using System.Windows;
using SnipPin.SetupShared;

namespace SnipPin.Uninstaller;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool silent = e.Args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("/quiet", StringComparison.OrdinalIgnoreCase));
        bool removeConfig = e.Args.Any(a => a.Equals("--remove-config", StringComparison.OrdinalIgnoreCase));
        string? dirArg = e.Args.FirstOrDefault(a => a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase));
        string installDir = dirArg != null
            ? dirArg.Substring("--dir=".Length).Trim('"')
            : Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)?.TrimEnd('\\')
              ?? InstallConstants.DefaultInstallDir;

        if (silent)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            UninstallerEngine.Run(installDir, removeConfig, scheduleSelfDelete: true);
            Shutdown(0);
            return;
        }

        var win = new MainWindow(installDir);
        MainWindow = win;
        win.Show();
    }
}

public static class UninstallerEngine
{
    public static void Run(
        string installDir,
        bool removeConfig,
        bool scheduleSelfDelete,
        bool removeShortcuts = true,
        bool removeRegistry = true,
        Action<int, string>? onProgress = null)
    {
        onProgress?.Invoke(10, "正在停止运行中的 SnipPin...");
        SystemHelper.StopRunningSnipPin(installDir);

        if (removeShortcuts)
        {
            onProgress?.Invoke(35, "正在移除快捷方式...");
            SystemHelper.TryDeleteFile(InstallConstants.DesktopShortcutPath);
            SystemHelper.TryDeleteFile(InstallConstants.StartMenuShortcutPath);
            SystemHelper.TryDeleteFile(InstallConstants.StartMenuUninstallShortcutPath);
            SystemHelper.TryDeleteDirectoryIfEmpty(InstallConstants.StartMenuFolderPath);
        }

        if (removeRegistry)
        {
            onProgress?.Invoke(60, "正在清理系统注册表与自启项...");
            SystemHelper.SetAutoStart(false, string.Empty);
            SystemHelper.DeleteUninstallEntry();
        }

        onProgress?.Invoke(72, "正在清理更新缓存...");
        SystemHelper.TryDeleteDirectory(InstallConstants.UpdateCacheDir);

        if (removeConfig)
        {
            onProgress?.Invoke(80, "正在删除用户配置文件...");
            try
            {
                if (Directory.Exists(InstallConstants.UserConfigDir))
                    Directory.Delete(InstallConstants.UserConfigDir, true);
            }
            catch { }
        }

        onProgress?.Invoke(90, "正在清理程序文件...");
        if (Directory.Exists(installDir) && SystemHelper.IsSafeUninstallTarget(installDir))
        {
            // Delete non-locked files immediately
            foreach (string file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { }
            }

            if (scheduleSelfDelete)
                SystemHelper.ScheduleSelfDelete(installDir);
        }

        onProgress?.Invoke(100, "卸载完成！");
    }
}
