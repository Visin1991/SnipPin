using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Windows;
using SnipPin.SetupShared;
using Application = System.Windows.Application;

namespace SnipPin.Installer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool silent = e.Args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("/quiet", StringComparison.OrdinalIgnoreCase));
        if (silent)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            bool upgradeMode = e.Args.Any(a => a.Equals("--upgrade", StringComparison.OrdinalIgnoreCase));
            var (existingDir, _) = SystemHelper.ReadInstalledInfo();

            string? dirArg = e.Args.FirstOrDefault(a => a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase));
            string installDir = dirArg != null
                ? dirArg.Substring("--dir=".Length).Trim('"')
                : (upgradeMode && !string.IsNullOrEmpty(existingDir) ? existingDir : InstallConstants.DefaultInstallDir);

            string? waitPidArg = e.Args.FirstOrDefault(a => a.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase));
            if (waitPidArg != null && int.TryParse(waitPidArg.Substring("--wait-pid=".Length), out int waitPid))
            {
                SystemHelper.WaitForProcessExit(waitPid, 8000);
            }

            bool hasDesktopFlag = e.Args.Any(a => a.Equals("--no-desktop", StringComparison.OrdinalIgnoreCase));
            bool hasStartMenuFlag = e.Args.Any(a => a.Equals("--no-startmenu", StringComparison.OrdinalIgnoreCase));
            bool hasAutoStartFlag = e.Args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
            bool hasNoAutoStartFlag = e.Args.Any(a => a.Equals("--no-autostart", StringComparison.OrdinalIgnoreCase));

            bool createDesktop = !hasDesktopFlag && (!upgradeMode || File.Exists(InstallConstants.DesktopShortcutPath));
            bool createStartMenu = !hasStartMenuFlag && (!upgradeMode || File.Exists(InstallConstants.StartMenuShortcutPath));
            bool autoStart = hasAutoStartFlag || (!hasNoAutoStartFlag && upgradeMode && SystemHelper.IsAutoStartEnabled());
            bool launchAfter = e.Args.Any(a => a.Equals("--launch", StringComparison.OrdinalIgnoreCase));
            bool skipRegistry = e.Args.Any(a => a.Equals("--no-registry", StringComparison.OrdinalIgnoreCase));

            try
            {
                InstallerEngine.Install(new InstallOptions
                {
                    InstallDir = installDir,
                    CreateDesktopShortcut = createDesktop,
                    CreateStartMenuShortcut = createStartMenu,
                    AutoStart = autoStart,
                    RegisterUninstallEntry = !skipRegistry
                });

                if (launchAfter)
                {
                    string exe = Path.Combine(installDir, InstallConstants.MainExeName);
                    if (File.Exists(exe))
                        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                }
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(1);
            }
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }
}

public sealed class InstallOptions
{
    public string InstallDir { get; set; } = InstallConstants.DefaultInstallDir;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool AutoStart { get; set; } = false;
    public bool RegisterUninstallEntry { get; set; } = true;
}

public static class InstallerEngine
{
    private const string PayloadResourceName = "SnipPin.Installer.payload.zip";

    public static void Install(InstallOptions opts, Action<int, string>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(opts.InstallDir))
            throw new ArgumentException("安装路径不能为空");

        string installDir = Path.GetFullPath(opts.InstallDir.Trim());

        onProgress?.Invoke(8, "正在检查并停止旧版 SnipPin 进程...");
        SystemHelper.StopRunningSnipPin(installDir);

        onProgress?.Invoke(18, "正在准备安装目录...");
        if (!Directory.Exists(installDir))
            Directory.CreateDirectory(installDir);

        long totalBytes = 0;
        var asm = Assembly.GetExecutingAssembly();
        using (var resStream = asm.GetManifestResourceStream(PayloadResourceName)
            ?? throw new InvalidOperationException("安装包内缺少程序载荷 payload.zip"))
        using (var archive = new ZipArchive(resStream, ZipArchiveMode.Read))
        {
            int count = Math.Max(1, archive.Entries.Count);
            int done = 0;
            foreach (var entry in archive.Entries)
            {
                string destPath = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
                if (!destPath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"检测到不安全的安装包路径: {entry.FullName}");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string? parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                    Directory.CreateDirectory(parent);

                using (var entryStream = entry.Open())
                using (var fs = File.Create(destPath))
                {
                    entryStream.CopyTo(fs);
                }

                totalBytes += entry.Length;
                done++;
                int pct = 20 + (int)(done * 55.0 / count);
                onProgress?.Invoke(pct, $"正在解压：{entry.Name}");
            }
        }

        string mainExe = Path.Combine(installDir, InstallConstants.MainExeName);
        string uninstallExe = Path.Combine(installDir, InstallConstants.UninstallerExeName);
        string iconPath = Path.Combine(installDir, InstallConstants.IconFileName);
        string resolvedIcon = File.Exists(iconPath) ? iconPath : mainExe;

        onProgress?.Invoke(82, "正在创建快捷方式...");
        if (opts.CreateDesktopShortcut)
        {
            SystemHelper.CreateShortcut(
                InstallConstants.DesktopShortcutPath,
                mainExe,
                installDir,
                "SnipPin - 截图与贴图工具",
                resolvedIcon);
        }

        if (opts.CreateStartMenuShortcut)
        {
            SystemHelper.CreateShortcut(
                InstallConstants.StartMenuShortcutPath,
                mainExe,
                installDir,
                "SnipPin - 截图与贴图工具",
                resolvedIcon);

            if (File.Exists(uninstallExe))
            {
                SystemHelper.CreateShortcut(
                    InstallConstants.StartMenuUninstallShortcutPath,
                    uninstallExe,
                    installDir,
                    "卸载 SnipPin",
                    resolvedIcon);
            }
        }

        if (opts.RegisterUninstallEntry)
        {
            onProgress?.Invoke(92, "正在注册 Windows 应用卸载信息...");
            SystemHelper.WriteUninstallEntry(installDir, totalBytes);
        }

        SystemHelper.SetAutoStart(opts.AutoStart, mainExe);
        onProgress?.Invoke(100, "安装完成！");
    }
}
