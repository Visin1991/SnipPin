using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SnipPin.Services;

/// <summary>
/// Lightweight, thread-safe daily rolling diagnostic log (%AppData%\SnipPin\logs\snippin-yyyy-MM-dd.log).
/// Logs operational metadata only (never clipboard text content or binary image data).
/// </summary>
public static class DiagnosticLog
{
    private const long MaxDailyFileBytes = 5L * 1024 * 1024; // 5 MB safety cap
    private const int RetentionDays = 7;

    private static readonly object Sync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static string? _customLogDir;
    private static string? _lastPrunedDay;
    private static bool _capNoticeWritten;

    public static string LogDirectory => _customLogDir ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SnipPin",
        "logs");

    public static string CurrentLogPath =>
        Path.Combine(LogDirectory, $"snippin-{DateTime.Now:yyyy-MM-dd}.log");

    public static void SetCustomDirectoryForTesting(string? directory)
    {
        lock (Sync)
        {
            _customLogDir = directory;
            _lastPrunedDay = null;
            _capNoticeWritten = false;
        }
    }

    public static void Info(string category, string message) => Write("INFO", category, message);
    public static void Warn(string category, string message) => Write("WARN", category, message);

    public static void Error(string category, string message, Exception? ex = null)
    {
        string text = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, text);
    }

    public static void OpenLogDirectory()
    {
        try
        {
            string dir = LogDirectory;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
        catch (Exception ex)
        {
            Error("Log", "OpenLogDirectory failed", ex);
        }
    }

    private static void Write(string level, string category, string message)
    {
        try
        {
            var now = DateTime.Now;
            string dayKey = now.ToString("yyyy-MM-dd");
            string cleanMsg = message.Replace('\r', ' ').Replace('\n', ' ');
            string line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [T{Environment.CurrentManagedThreadId}] [{category}] {cleanMsg}{Environment.NewLine}";

            lock (Sync)
            {
                string dir = LogDirectory;
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                if (!string.Equals(_lastPrunedDay, dayKey, StringComparison.Ordinal))
                {
                    _lastPrunedDay = dayKey;
                    _capNoticeWritten = false;
                    PruneOldLogs(dir, now.Date.AddDays(-RetentionDays));
                }

                string path = Path.Combine(dir, $"snippin-{dayKey}.log");
                if (File.Exists(path) && new FileInfo(path).Length >= MaxDailyFileBytes)
                {
                    if (!_capNoticeWritten)
                    {
                        _capNoticeWritten = true;
                        string notice = $"{now:yyyy-MM-dd HH:mm:ss.fff} [WARN] [Log] Daily log cap (5 MB) reached; suppressing further writes today.{Environment.NewLine}";
                        File.AppendAllText(path, notice, Utf8NoBom);
                    }
                    return;
                }

                File.AppendAllText(path, line, Utf8NoBom);
            }
        }
        catch
        {
            // Logging must never crash the application
        }
    }

    private static void PruneOldLogs(string dir, DateTime cutoffDate)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "snippin-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file).Date < cutoffDate)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }
}
