using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SnipPin.Models;

namespace SnipPin.Services;

public sealed class ConfigService
{
    private const string RunRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "SnipPin";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigPath { get; }
    public AppConfig Config { get; private set; }

    public event Action<AppConfig>? ConfigChanged;

    public ConfigService(string? customConfigPath = null)
    {
        ConfigPath = customConfigPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnipPin",
            "config.json");
        Config = LoadInternal();
    }

    private AppConfig LoadInternal()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    Normalize(cfg);
                    return cfg;
                }
            }
        }
        catch { }
        return AppConfig.Default;
    }

    private static void Normalize(AppConfig cfg)
    {
        cfg.MaskOpacity = Math.Clamp(cfg.MaskOpacity, 0.1, 0.85);
        if (!Enum.IsDefined(cfg.TrayLeftClickAction))
            cfg.TrayLeftClickAction = TrayLeftClickAction.OpenBoard;
        cfg.JpegQuality = Math.Clamp(cfg.JpegQuality, 30, 100);
        cfg.MaxHistoryCount = Math.Clamp(cfg.MaxHistoryCount, 3, 50);
        cfg.DefaultStrokeWidth = Math.Clamp(cfg.DefaultStrokeWidth, 1.0, 24.0);
        cfg.DefaultFontSize = Math.Clamp(cfg.DefaultFontSize, 10.0, 72.0);
        cfg.DefaultMosaicBlockSize = Math.Clamp(cfg.DefaultMosaicBlockSize, 4, 36);
        cfg.DefaultPinOpacity = Math.Clamp(cfg.DefaultPinOpacity, 0.2, 1.0);
        cfg.PinZoomStep = Math.Clamp(cfg.PinZoomStep, 0.05, 0.3);
        cfg.PinTextCardFontSize = Math.Clamp(cfg.PinTextCardFontSize, 10.0, 40.0);
        cfg.PinMaxInitialSize = Math.Clamp(cfg.PinMaxInitialSize, 200, 4000);
        cfg.VideoFps = Math.Clamp(cfg.VideoFps, 10, 60);
        cfg.VideoBitrateMbps = Math.Clamp(cfg.VideoBitrateMbps, 1, 25);
        cfg.GifFps = Math.Clamp(cfg.GifFps, 4, 24);
        cfg.GifMaxWidth = cfg.GifMaxWidth <= 0 ? 0 : Math.Clamp(cfg.GifMaxWidth, 240, 2560);
        cfg.GifQuality = Math.Clamp(cfg.GifQuality, 0, 2);
        cfg.RecordCountdownSeconds = Math.Clamp(cfg.RecordCountdownSeconds, 0, 10);
        if (string.IsNullOrWhiteSpace(cfg.SaveDirectory))
            cfg.SaveDirectory = AppConfig.Default.SaveDirectory;
        if (string.IsNullOrWhiteSpace(cfg.FileNamePattern))
            cfg.FileNamePattern = AppConfig.Default.FileNamePattern;
        if (string.IsNullOrWhiteSpace(cfg.RecordFileNamePattern))
            cfg.RecordFileNamePattern = AppConfig.Default.RecordFileNamePattern;
        if (string.IsNullOrWhiteSpace(cfg.BorderColorHex))
            cfg.BorderColorHex = AppConfig.Default.BorderColorHex;
        if (string.IsNullOrWhiteSpace(cfg.UpdateRepoOwner))
            cfg.UpdateRepoOwner = AppConfig.Default.UpdateRepoOwner;
        if (string.IsNullOrWhiteSpace(cfg.UpdateRepoName))
            cfg.UpdateRepoName = AppConfig.Default.UpdateRepoName;
        cfg.IgnoredUpdateVersion ??= string.Empty;
        cfg.ActiveBoardFolder ??= string.Empty;
        cfg.RecentBoardFolders ??= new System.Collections.Generic.List<string>();
        cfg.HotkeySnip ??= AppConfig.Default.HotkeySnip;
        cfg.HotkeyPin ??= AppConfig.Default.HotkeyPin;
        cfg.HotkeyBoard ??= AppConfig.Default.HotkeyBoard;
        cfg.HotkeyTogglePins ??= AppConfig.Default.HotkeyTogglePins;
        cfg.HotkeyToggleClickThrough ??= AppConfig.Default.HotkeyToggleClickThrough;
        cfg.HotkeyQuickSave ??= AppConfig.Default.HotkeyQuickSave;
        cfg.HotkeyRecordVideo ??= AppConfig.Default.HotkeyRecordVideo;
        cfg.HotkeyRecordGif ??= AppConfig.Default.HotkeyRecordGif;
    }

    public void Save(AppConfig updated, bool applyStartup = true)
    {
        Normalize(updated);
        Config = updated;

        string? dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(Config, JsonOptions);
        File.WriteAllText(ConfigPath, json);

        if (applyStartup)
            TrySetStartWithWindows(Config.StartWithWindows);

        ConfigChanged?.Invoke(Config);
    }

    public static void TrySetStartWithWindows(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key == null) return;
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(AppRegistryName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    public string BuildSaveFilePath(string extension = ".png")
        => BuildFilePathFromPattern(Config.FileNamePattern, extension);

    public string BuildRecordFilePath(string extension = ".mp4")
        => BuildFilePathFromPattern(Config.RecordFileNamePattern, extension);

    private string BuildFilePathFromPattern(string pattern, string extension)
    {
        string name = FormatPattern(pattern, DateTime.Now);
        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        if (!extension.StartsWith('.')) extension = "." + extension;
        string dir = Config.SaveDirectory;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        string candidate = Path.Combine(dir, name + extension);
        int idx = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{name}_{idx}{extension}");
            idx++;
        }
        return candidate;
    }

    private static string FormatPattern(string pattern, DateTime now)
    {
        // Support {yyyy-MM-dd_HH-mm-ss} style tokens as well as plain date formats
        return System.Text.RegularExpressions.Regex.Replace(
            pattern,
            @"\{([^}]+)\}",
            m =>
            {
                try { return now.ToString(m.Groups[1].Value); }
                catch { return m.Value; }
            });
    }
}
