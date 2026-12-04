using System.Text.Json;

namespace Jietu;

public static class SettingsService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// 最近一次 Load 的问题说明（如「设置文件已损坏，已备份并恢复默认设置」），成功加载后为 null。
    /// AppHost 在构造后立刻取一次，用于给用户可见提示。
    /// </summary>
    public static string? LastLoadError { get; private set; }

    /// <summary>最近一次 Save 的问题说明，成功保存后为 null。AppHost 据此提示「设置没能写进磁盘」。</summary>
    public static string? LastSaveError { get; private set; }

    /// <summary>
    /// 最近一次 Load 时设置文件尚不存在（或已损坏重建），即还没有任何用户偏好。
    /// 供启动对账（StartupService.Reconcile）判断是否采纳安装包写入的自启项；
    /// 用户有过偏好之后就严格以设置为准，不再看注册表。
    /// </summary>
    public static bool IsFirstRun { get; private set; }

    public static AppSettings Load(string path)
    {
        LastLoadError = null;
        IsFirstRun = false;
        try
        {
            if (!File.Exists(path))
            {
                IsFirstRun = true;
                return new AppSettings();
            }

            AppSettings? settings;
            try
            {
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options);
            }
            catch (Exception ex)
            {
                return ResetBroken(path, ex);
            }

            if (settings == null)
            {
                return ResetBroken(path, null);
            }

            Normalize(settings);
            return settings;
        }
        catch (Exception ex)
        {
            // 读盘等非解析失败不备份源文件，直接把默认值交出去。
            Log.Error(ex);
            LastLoadError = "读取设置失败，已使用默认设置：" + ex.Message;
            return new AppSettings();
        }
    }

    private static readonly Lock SaveGate = new();

    public static bool Save(string path, AppSettings settings)
    {
        lock (SaveGate)
        {
            LastSaveError = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var json = JsonSerializer.Serialize(settings, Options);
                var temporary = path + ".tmp";
                // WriteThrough + FlushToDisk：写完只进 OS 缓存时，断电可能让重命名元数据
                // 先于文件数据落盘，settings.json 变成 0 字节/半截。设置写入低频，fsync 的开销可以接受。
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporary, path, overwrite: true);
                LastLoadError = null;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                LastSaveError = "保存设置失败（重启后会回退到上次设置）：" + ex.Message;
                try
                {
                    File.Delete(path + ".tmp");
                }
                catch
                {
                    // 临时文件删不掉不影响主流程。
                }

                return false;
            }
        }
    }

    /// <summary>
    /// 把坏掉的设置文件改名成 &lt;path&gt;.bad-yyyyMMdd-HHmmss 备份，再回退默认值。
    /// 备份本身失败也不影响回退，只是会丢失现场。
    /// </summary>
    private static AppSettings ResetBroken(string path, Exception? exception)
    {
        // 损坏重建后同样等于「尚无用户偏好」，让启动对账可以采纳安装包写入的自启项。
        IsFirstRun = true;
        if (exception == null)
        {
            Log.Info("设置文件内容为空，按损坏处理。");
        }
        else
        {
            Log.Error(exception);
        }

        var backup = BackupBroken(path);
        LastLoadError = backup == null
            ? "设置文件已损坏，已恢复默认设置。"
            : $"设置文件已损坏，已备份为 {Path.GetFileName(backup)} 并恢复默认设置。";
        return new AppSettings();
    }

    private static string? BackupBroken(string path)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = $"{path}.bad-{stamp}";
            for (var attempt = 1; File.Exists(backup); attempt++)
            {
                backup = $"{path}.bad-{stamp}-{attempt}";
            }

            File.Move(path, backup);
            Log.Info("设置文件已备份到 " + backup);
            return backup;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return null;
        }
    }

    /// <summary>
    /// 逐字段兜底：手改或跨版本残留的 null / 非法值一律归一，避免后续功能拿到脏数据。
    /// </summary>
    private static void Normalize(AppSettings settings)
    {
        var defaults = new AppSettings();
        if (string.IsNullOrWhiteSpace(settings.RegionHotkey))
        {
            settings.RegionHotkey = defaults.RegionHotkey;
        }

        if (string.IsNullOrWhiteSpace(settings.HistoryHotkey))
        {
            settings.HistoryHotkey = defaults.HistoryHotkey;
        }

        if (string.IsNullOrWhiteSpace(settings.VaultHotkey))
        {
            settings.VaultHotkey = defaults.VaultHotkey;
        }

        if (string.IsNullOrWhiteSpace(settings.MarkdownHotkey))
        {
            settings.MarkdownHotkey = defaults.MarkdownHotkey;
        }

        // 0 = 不按空闲锁定（锁屏/睡眠仍会锁），上限 8 小时。
        settings.VaultLockMinutes = Math.Clamp(settings.VaultLockMinutes, 0, 480);

        settings.SaveFolder ??= "";
        settings.LastMarkdownPath ??= "";
        settings.RecentMarkdown = NormalizeRecentPaths(settings.RecentMarkdown, 10);
        settings.MarkdownFontSize = Math.Clamp(settings.MarkdownFontSize == 0 ? 16 : settings.MarkdownFontSize, 12, 24);
        settings.MarkdownMeasure = string.Equals(settings.MarkdownMeasure?.Trim(), "wide", StringComparison.OrdinalIgnoreCase)
            ? "wide"
            : "standard";
        settings.MarkdownWindowWidth = settings.MarkdownWindowWidth <= 0
            ? defaults.MarkdownWindowWidth
            : Math.Clamp(settings.MarkdownWindowWidth, 560, 3840);
        settings.MarkdownWindowHeight = settings.MarkdownWindowHeight <= 0
            ? defaults.MarkdownWindowHeight
            : Math.Clamp(settings.MarkdownWindowHeight, 420, 2160);
        settings.IgnoredProcesses = ProcessNames.Normalize(settings.IgnoredProcesses);
        settings.OsdDisplay = NormalizeOsdDisplay(settings.OsdDisplay);
        settings.MultiMonitorCaptureMode = NormalizeCaptureMode(settings.MultiMonitorCaptureMode);
        settings.RetentionDays = Math.Clamp(settings.RetentionDays, 1, 3650);
    }

    private static List<string> NormalizeRecentPaths(List<string>? raw, int max)
    {
        if (raw is not { Count: > 0 })
        {
            return [];
        }

        var result = new List<string>(Math.Min(raw.Count, max));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var trimmed = item?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !seen.Add(trimmed))
            {
                continue;
            }

            result.Add(trimmed);
            if (result.Count >= max)
            {
                break;
            }
        }

        return result;
    }

    private static string NormalizeOsdDisplay(string? value)
        => string.Equals(value?.Trim(), "FollowCursor", StringComparison.OrdinalIgnoreCase) ? "FollowCursor" : "Primary";

    private static string NormalizeCaptureMode(string? value)
    {
        var text = value?.Trim();
        if (string.Equals(text, "AllMonitors", StringComparison.OrdinalIgnoreCase))
        {
            return "AllMonitors";
        }

        return string.Equals(text, "ActiveMonitor", StringComparison.OrdinalIgnoreCase) ? "ActiveMonitor" : "Auto";
    }
}
