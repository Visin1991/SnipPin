using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SnipPin.Models;

namespace SnipPin.Services;

public sealed class UpdateInfo
{
    public string TagName { get; init; } = string.Empty;
    public Version Version { get; init; } = new(0, 0, 0);
    public string Title { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string HtmlUrl { get; init; } = string.Empty;
    public string? DownloadUrl { get; init; }
    public string? AssetFileName { get; init; }
    public long AssetSizeBytes { get; init; }
    public string? Sha256Hex { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }

    public string DisplayVersion => $"v{Version.Major}.{Version.Minor}.{Math.Max(0, Version.Build)}";
}

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasUpdate { get; init; }
    public UpdateInfo? Latest { get; init; }
    public string? ErrorMessage { get; init; }
}

public readonly record struct DownloadProgress(long BytesRead, long TotalBytes, double BytesPerSecond)
{
    public double Percentage => TotalBytes > 0 ? Math.Clamp(BytesRead * 100.0 / TotalBytes, 0, 100) : 0;
}

public static class UpdateService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient NoRedirectHttp = CreateNoRedirectClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SnipPin", CurrentVersionString));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static HttpClient CreateNoRedirectClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SnipPin", CurrentVersionString));
        return client;
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            if (v == null) return new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionString => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{Math.Max(0, CurrentVersion.Build)}";
    public static string CurrentVersionTag => $"v{CurrentVersionString}";

    public static string UpdateCacheDir => Path.Combine(Path.GetTempPath(), "SnipPin-Updates");

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(AppConfig config, CancellationToken ct = default)
    {
        string owner = string.IsNullOrWhiteSpace(config.UpdateRepoOwner) ? "Visin1991" : config.UpdateRepoOwner.Trim();
        string repo = string.IsNullOrWhiteSpace(config.UpdateRepoName) ? "SnipPin" : config.UpdateRepoName.Trim();
        string apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

        try
        {
            using var resp = await Http.GetAsync(apiUrl, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult { Success = true, HasUpdate = false };
            }
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                DiagnosticLog.Warn("Update", $"GitHub API returned HTTP {code}, falling back to web releases redirect");
                var fallback = await CheckViaWebRedirectAsync(owner, repo, ct).ConfigureAwait(false);
                if (fallback != null)
                    return fallback;

                return new UpdateCheckResult
                {
                    Success = false,
                    ErrorMessage = $"检查更新失败（HTTP {code}）"
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var info = ParseLatestReleaseJson(json);
            if (info == null)
            {
                return new UpdateCheckResult { Success = true, HasUpdate = false };
            }

            bool hasUpdate = info.Version > CurrentVersion;
            DiagnosticLog.Info("Update", $"API check OK latest={info.DisplayVersion} current={CurrentVersionTag} hasUpdate={hasUpdate}");
            return new UpdateCheckResult
            {
                Success = true,
                HasUpdate = hasUpdate,
                Latest = info
            };
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult { Success = false, ErrorMessage = "检查更新已取消" };
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Update", "CheckForUpdatesAsync failed", ex);
            return new UpdateCheckResult { Success = false, ErrorMessage = $"网络异常：{ex.Message}" };
        }
    }

    public static async Task<UpdateCheckResult?> CheckViaWebRedirectAsync(string owner, string repo, CancellationToken ct = default)
    {
        try
        {
            string latestPageUrl = $"https://github.com/{owner}/{repo}/releases/latest";
            using var resp = await NoRedirectHttp.GetAsync(latestPageUrl, ct).ConfigureAwait(false);
            var location = resp.Headers.Location?.ToString();
            if (string.IsNullOrWhiteSpace(location))
            {
                DiagnosticLog.Warn("Update", $"Web redirect missing Location (HTTP {(int)resp.StatusCode})");
                return null;
            }

            const string marker = "/releases/tag/";
            int idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                if (location.TrimEnd('/').EndsWith("/releases", StringComparison.OrdinalIgnoreCase))
                    return new UpdateCheckResult { Success = true, HasUpdate = false };
                DiagnosticLog.Warn("Update", $"Unexpected web redirect target: {location}");
                return null;
            }

            string tag = Uri.UnescapeDataString(location[(idx + marker.Length)..].Split('?', '#')[0].Trim('/'));
            if (!TryParseVersion(tag, out var version))
            {
                DiagnosticLog.Warn("Update", $"Could not parse version from tag '{tag}'");
                return null;
            }

            string htmlUrl = $"https://github.com/{owner}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";
            string? downloadUrl = null;
            string? assetName = null;
            string? sha256Hex = null;

            try
            {
                string assetsUrl = $"https://github.com/{owner}/{repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";
                string html = await NoRedirectHttp.GetStringAsync(assetsUrl, ct).ConfigureAwait(false);
                (downloadUrl, assetName, sha256Hex) = ParseExpandedAssetsHtml(html, owner, repo);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Warn("Update", $"expanded_assets fetch failed for {tag}: {ex.Message}");
            }

            var info = new UpdateInfo
            {
                TagName = tag,
                Version = version,
                Title = $"SnipPin {tag}",
                ReleaseNotes = "当前通过 GitHub Releases 页面通道检测到新版本（API 请求受限已自动切换）。\n可点击「发布页」查看完整更新说明，或直接点击「立即更新」下载并自动校验安装。",
                HtmlUrl = htmlUrl,
                DownloadUrl = downloadUrl,
                AssetFileName = assetName,
                Sha256Hex = sha256Hex
            };

            bool hasUpdate = info.Version > CurrentVersion;
            DiagnosticLog.Info("Update", $"Web fallback OK latest={info.DisplayVersion} current={CurrentVersionTag} hasUpdate={hasUpdate} hasAsset={downloadUrl != null} hasSha256={sha256Hex != null}");
            return new UpdateCheckResult
            {
                Success = true,
                HasUpdate = hasUpdate,
                Latest = info
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Update", $"Web fallback failed: {ex.Message}");
            return null;
        }
    }

    public static (string? DownloadUrl, string? AssetName, string? Sha256Hex) ParseExpandedAssetsHtml(string html, string owner, string repo)
    {
        if (string.IsNullOrEmpty(html)) return (null, null, null);

        string escapedOwner = Regex.Escape(owner);
        string escapedRepo = Regex.Escape(repo);
        var liMatches = Regex.Matches(html, @"<li\b[^>]*>.*?</li>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

        string? fallbackUrl = null;
        string? fallbackName = null;
        string? fallbackSha = null;

        foreach (Match li in liMatches)
        {
            var hrefMatch = Regex.Match(
                li.Value,
                $@"href=""(/{escapedOwner}/{escapedRepo}/releases/download/[^""]+/([^""/]+\.exe))""",
                RegexOptions.IgnoreCase);
            if (!hrefMatch.Success) continue;

            string fullUrl = "https://github.com" + hrefMatch.Groups[1].Value;
            string name = Uri.UnescapeDataString(hrefMatch.Groups[2].Value);
            var shaMatch = Regex.Match(li.Value, @"sha256:([0-9a-fA-F]{64})", RegexOptions.IgnoreCase);
            string? sha = shaMatch.Success ? shaMatch.Groups[1].Value : null;

            if (name.Equals("SnipPin-Setup.exe", StringComparison.OrdinalIgnoreCase))
                return (fullUrl, name, sha);

            if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase) && fallbackUrl == null)
            {
                fallbackUrl = fullUrl;
                fallbackName = name;
                fallbackSha = sha;
            }
        }

        return (fallbackUrl, fallbackName, fallbackSha);
    }

    public static UpdateInfo? ParseLatestReleaseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
            return null;
        if (root.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean())
            return null;

        string tag = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? string.Empty) : string.Empty;
        if (!TryParseVersion(tag, out var version))
            return null;

        string title = root.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? tag) : tag;
        string body = root.TryGetProperty("body", out var bodyProp) ? (bodyProp.GetString() ?? string.Empty) : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? string.Empty) : string.Empty;
        DateTimeOffset? published = null;
        if (root.TryGetProperty("published_at", out var pubProp) && DateTimeOffset.TryParse(pubProp.GetString(), out var dt))
            published = dt;

        string? downloadUrl = null;
        string? assetName = null;
        long assetSize = 0;
        string? sha256Hex = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                string aname = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? string.Empty) : string.Empty;
                if (!aname.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isExactSetup = aname.Equals("SnipPin-Setup.exe", StringComparison.OrdinalIgnoreCase);
                bool isSetupLike = aname.Contains("Setup", StringComparison.OrdinalIgnoreCase);
                if (!isExactSetup && (!isSetupLike || downloadUrl != null))
                    continue;

                downloadUrl = asset.TryGetProperty("browser_download_url", out var dlProp) ? dlProp.GetString() : null;
                assetName = aname;
                assetSize = asset.TryGetProperty("size", out var szProp) ? szProp.GetInt64() : 0;

                if (asset.TryGetProperty("digest", out var dgProp) && dgProp.GetString() is string dg
                    && dg.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha256Hex = dg.Substring("sha256:".Length).Trim();
                }

                if (isExactSetup) break;
            }
        }

        return new UpdateInfo
        {
            TagName = tag,
            Version = version,
            Title = string.IsNullOrWhiteSpace(title) ? tag : title,
            ReleaseNotes = body,
            HtmlUrl = htmlUrl,
            DownloadUrl = downloadUrl,
            AssetFileName = assetName,
            AssetSizeBytes = assetSize,
            Sha256Hex = sha256Hex,
            PublishedAt = published
        };
    }

    public static bool TryParseVersion(string? tagOrVersion, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagOrVersion)) return false;

        string s = tagOrVersion.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        // Strip pre-release suffix like "-beta.1" or "+build"
        int dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) s = s[..dash];

        string[] parts = s.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
            return false;
        int build = parts.Length >= 3 && int.TryParse(parts[2], out int b) ? b : 0;
        version = new Version(major, minor, build);
        return true;
    }

    public static async Task<string> DownloadInstallerAsync(
        UpdateInfo info,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            throw new InvalidOperationException("该版本未包含可下载的安装包资产");

        if (!Directory.Exists(UpdateCacheDir))
            Directory.CreateDirectory(UpdateCacheDir);

        string safeTag = info.DisplayVersion.Replace(Path.DirectorySeparatorChar, '_').Replace(Path.AltDirectorySeparatorChar, '_');
        string destPath = Path.Combine(UpdateCacheDir, $"SnipPin-Setup-{safeTag}.exe");
        string tempPath = destPath + ".part";

        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SnipPin", CurrentVersionString));

        using var resp = await downloadClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
        long bytesRead = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = 0;

        try
        {
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    bytesRead += read;
                    long elapsed = sw.ElapsedMilliseconds;
                    if (elapsed - lastReportMs >= 80 || bytesRead == totalBytes)
                    {
                        double bps = elapsed > 0 ? bytesRead * 1000.0 / elapsed : 0;
                        progress?.Report(new DownloadProgress(bytesRead, totalBytes, bps));
                        lastReportMs = elapsed;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(info.Sha256Hex))
            {
                string actual = ComputeSha256(tempPath);
                if (!actual.Equals(info.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"安装包 SHA-256 校验失败（预期 {info.Sha256Hex[..8]}…，实际 {actual[..8]}…）");
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tempPath, destPath);
            return destPath;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash);
    }

    public static void LaunchInstallerForUpgrade(string installerPath)
    {
        string currentDir = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SnipPin");
        int currentPid = Environment.ProcessId;

        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = $"/S --wait-pid={currentPid} --dir=\"{currentDir.TrimEnd('\\')}\" --upgrade --launch",
            UseShellExecute = true
        };
        Process.Start(psi);
    }
}
