using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jietu;

internal sealed record UpdateCheckResult(bool HasUpdate, string LatestTag, string ReleaseUrl);

/// <summary>
/// 更新检查与诊断包导出：纯逻辑独立封装，便于单元测试（版本解析、敏感字段脱敏）。
/// </summary>
internal static class AppDiagnostics
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/yw1528101170-ui/SnapFlow/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/yw1528101170-ui/SnapFlow/releases/latest";

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
    };

    private static readonly JsonSerializerOptions IndentedCamelJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    static AppDiagnostics()
    {
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("SnapFlow-UpdateCheck/1.0");
    }

    public static Version CurrentVersion()
    {
        var info = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            var clean = plus > 0 ? info[..plus] : info;
            if (Version.TryParse(clean, out var parsed))
            {
                return parsed;
            }
        }

        return Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
    }

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(
        Version? currentVersion = null,
        HttpClient? http = null,
        CancellationToken ct = default)
    {
        var client = http ?? SharedHttp;
        using var response = await client.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseReleaseInfo(json, currentVersion ?? CurrentVersion());
    }

    internal static UpdateCheckResult ParseReleaseInfo(string json, Version currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        var url = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;

        var normalizedTag = tag.Trim().TrimStart('v', 'V');
        var hasUpdate = Version.TryParse(normalizedTag, out var latest)
            && NormalizeVersion(latest) > NormalizeVersion(currentVersion);

        return new UpdateCheckResult(hasUpdate, tag.Trim(), string.IsNullOrWhiteSpace(url) ? ReleasesPageUrl : url);
    }

    private static Version NormalizeVersion(Version v)
        => new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    /// <summary>导出前对设置文件做脱敏：绝不把 DPAPI 密文或明文 API Key 写进诊断包。</summary>
    internal static string SanitizeSettingsJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return "{}";
        }

        try
        {
            if (JsonNode.Parse(rawJson) is JsonObject obj)
            {
                if (obj.TryGetPropertyValue("aiApiKey", out var keyNode)
                    && keyNode is not null
                    && !string.IsNullOrEmpty(keyNode.ToString()))
                {
                    obj["aiApiKey"] = "***REDACTED***";
                }

                return obj.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                });
            }
        }
        catch
        {
        }

        return "{ \"error\": \"invalid-settings-json\" }";
    }

    public static async Task ExportBundleAsync(string zipPath, AppSettings currentSettings)
    {
        await Task.Run(() =>
        {
            var tempZip = zipPath + ".tmp";
            try
            {
                using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    WriteTextEntry(archive, "system-info.txt", BuildSystemSummary(currentSettings));

                    var rawSettings = File.Exists(AppPaths.SettingsFile)
                        ? File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8)
                        : JsonSerializer.Serialize(currentSettings, IndentedCamelJson);
                    WriteTextEntry(archive, "settings.sanitized.json", SanitizeSettingsJson(rawSettings));

                    var logPath = Path.Combine(AppPaths.Root, "log.txt");
                    if (File.Exists(logPath))
                    {
                        using var logStream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        var entry = archive.CreateEntry("log.txt", CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        logStream.CopyTo(entryStream);
                    }
                }

                File.Move(tempZip, zipPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                throw;
            }
        }).ConfigureAwait(false);
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildSystemSummary(AppSettings settings)
    {
        var missing = EditorAssets.MissingFiles();
        var sb = new StringBuilder();
        sb.AppendLine($"SnapFlow Version : {CurrentVersion()}");
        sb.AppendLine($"Generated Utc    : {DateTimeOffset.UtcNow:O}");
        sb.AppendLine($"OS               : {Environment.OSVersion}");
        sb.AppendLine($".NET             : {Environment.Version}");
        sb.AppendLine($"x64 Process      : {Environment.Is64BitProcess}");
        sb.AppendLine($"BaseDirectory    : {AppContext.BaseDirectory}");
        sb.AppendLine($"DataDirectory    : {AppPaths.Root}");
        sb.AppendLine($"Vault Exists     : {File.Exists(AppPaths.VaultFile)}");
        sb.AppendLine($"History Exists   : {File.Exists(AppPaths.Database)}");
        sb.AppendLine($"ShowOsd          : {settings.ShowOsd} ({settings.OsdDisplay})");
        sb.AppendLine($"MultiMonitorMode : {settings.MultiMonitorCaptureMode}");
        sb.AppendLine($"Markdown Assets  : {(missing.Count == 0 ? "OK" : "Missing: " + string.Join(", ", missing))}");
        return sb.ToString();
    }
}
