using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace SnipPin.SetupShared;

public static class InstallConstants
{
    public const string AppId = "SnipPin";
    public const string AppDisplayName = "SnipPin";
    public const string AppPublisher = "SnipPin";
    public const string MainExeName = "SnipPin.exe";
    public const string UninstallerExeName = "Uninstall.exe";
    public const string IconFileName = "icon.ico";

    public const string UninstallRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SnipPin";
    public const string RunRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public static string AppVersion
    {
        get
        {
            var ver = Assembly.GetEntryAssembly()?.GetName().Version;
            if (ver == null) return "1.0.0";
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "SnipPin");

    public static string UserConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SnipPin");

    public static string UpdateCacheDir => Path.Combine(
        Path.GetTempPath(),
        "SnipPin-Updates");

    public static string DesktopShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "SnipPin.lnk");

    public static string StartMenuFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        "Programs",
        "SnipPin");

    public static string StartMenuShortcutPath => Path.Combine(StartMenuFolderPath, "SnipPin.lnk");
    public static string StartMenuUninstallShortcutPath => Path.Combine(StartMenuFolderPath, "卸载 SnipPin.lnk");
}

public static class SystemHelper
{
    public static (string? InstallDir, string? Version) ReadInstalledInfo(string? customRegistryPath = null)
    {
        try
        {
            string keyPath = customRegistryPath ?? InstallConstants.UninstallRegistryKeyPath;
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
            if (key == null) return (null, null);
            string? dir = key.GetValue("InstallLocation") as string;
            string? ver = key.GetValue("DisplayVersion") as string;
            return (string.IsNullOrWhiteSpace(dir) ? null : dir, string.IsNullOrWhiteSpace(ver) ? null : ver);
        }
        catch
        {
            return (null, null);
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InstallConstants.RunRegistryKeyPath, writable: false);
            return key?.GetValue(InstallConstants.AppId) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void WaitForProcessExit(int pid, int timeoutMs = 8000)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            p.WaitForExit(timeoutMs);
        }
        catch
        {
            // Process already exited
        }
    }

    public static void StopRunningSnipPin(string? installDir = null)
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("SnipPin"))
            {
                try
                {
                    if (!string.IsNullOrEmpty(installDir))
                    {
                        try
                        {
                            string? exe = p.MainModule?.FileName;
                            if (exe != null && !exe.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                            {
                                // Still close matching app instance to release single-instance mutex
                            }
                        }
                        catch { }
                    }
                    try { p.CloseMainWindow(); } catch { }
                    if (!p.WaitForExit(800))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    public static void SetAutoStart(bool enable, string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(InstallConstants.RunRegistryKeyPath, writable: true);
            if (key == null) return;
            if (enable)
                key.SetValue(InstallConstants.AppId, $"\"{exePath}\"");
            else
                key.DeleteValue(InstallConstants.AppId, throwOnMissingValue: false);
        }
        catch { }
    }

    public static void WriteUninstallEntry(string installDir, long estimatedSizeBytes, string? customRegistryPath = null)
    {
        string keyPath = customRegistryPath ?? InstallConstants.UninstallRegistryKeyPath;
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
        if (key == null) return;

        string mainExe = Path.Combine(installDir, InstallConstants.MainExeName);
        string uninstallExe = Path.Combine(installDir, InstallConstants.UninstallerExeName);
        string iconPath = File.Exists(Path.Combine(installDir, InstallConstants.IconFileName))
            ? Path.Combine(installDir, InstallConstants.IconFileName)
            : mainExe;

        key.SetValue("DisplayName", InstallConstants.AppDisplayName);
        key.SetValue("DisplayVersion", InstallConstants.AppVersion);
        key.SetValue("Publisher", InstallConstants.AppPublisher);
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", iconPath);
        key.SetValue("UninstallString", $"\"{uninstallExe}\"");
        key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" /S");
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Max(1, estimatedSizeBytes / 1024), RegistryValueKind.DWord);
        key.SetValue("URLInfoAbout", "https://github.com/Visin1991/SnipPin");
        key.SetValue("URLUpdateInfo", "https://github.com/Visin1991/SnipPin/releases");
        key.SetValue("Comments", "轻量高效的 Windows 截图、标注、录屏与贴图工具");
    }

    public static void DeleteUninstallEntry(string? customRegistryPath = null)
    {
        string keyPath = customRegistryPath ?? InstallConstants.UninstallRegistryKeyPath;
        try { Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false); } catch { }
    }

    public static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description, string? iconPath = null)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var link = (IShellLinkW)new ShellLink();
        link.SetPath(targetPath);
        link.SetWorkingDirectory(workingDir);
        link.SetDescription(description);
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
            link.SetIconLocation(iconPath, 0);

        var persist = (IPersistFile)link;
        persist.Save(shortcutPath, false);
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }

    public static void TryDeleteDirectoryIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                Directory.Delete(dir, false);
        }
        catch { }
    }

    public static void ScheduleSelfDelete(string installDir)
    {
        // Escape quotes and '%' defensively before spawning a brief cleanup batch
        string safeDir = installDir.Replace("\"", "").Replace("%", "%%").TrimEnd('\\');
        string batPath = Path.Combine(Path.GetTempPath(), $"snippin_cleanup_{Guid.NewGuid():N}.cmd");
        string script =
            "@echo off\r\n" +
            "chcp 65001 >nul\r\n" +
            "ping -n 3 127.0.0.1 >nul\r\n" +
            $"rmdir /s /q \"{safeDir}\"\r\n" +
            "del /f /q \"%~f0\" >nul 2>&1\r\n";

        File.WriteAllText(batPath, script, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{batPath}\"",
            WorkingDirectory = Path.GetTempPath(),
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(psi);
    }

    public static bool IsSafeUninstallTarget(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Length <= 3 || full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
            return false;
        string? parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent)) return false;
        string name = Path.GetFileName(full);
        return name.Equals("SnipPin", StringComparison.OrdinalIgnoreCase)
               || File.Exists(Path.Combine(full, InstallConstants.MainExeName))
               || File.Exists(Path.Combine(full, InstallConstants.UninstallerExeName));
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
