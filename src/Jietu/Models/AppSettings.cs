namespace Jietu;

public sealed class AppSettings
{
    // 保留天数的唯一权威值：UI 与服务的边界校验一律引用这里的常量。
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 3650;

    public const string DefaultRegionHotkey = "Alt+A";
    public const string DefaultHistoryHotkey = "Alt+V";
    public const string DefaultVaultHotkey = "Alt+P";
    public const string DefaultMarkdownHotkey = "Alt+M";
    public string RegionHotkey { get; set; } = DefaultRegionHotkey;
    public string HistoryHotkey { get; set; } = DefaultHistoryHotkey;
    /// <summary>Markdown 笔记窗口的热键。</summary>
    public string MarkdownHotkey { get; set; } = DefaultMarkdownHotkey;
    /// <summary>上一次编辑的笔记路径。按热键唤出时接着打开它，省掉"每次都要重新选文件"。</summary>
    public string LastMarkdownPath { get; set; } = "";
    /// <summary>最近打开或保存过的 Markdown 笔记路径列表（最多保留 10 条）。</summary>
    public List<string> RecentMarkdown { get; set; } = [];
    /// <summary>Markdown 阅读字号（像素，12–24）。</summary>
    public int MarkdownFontSize { get; set; } = 16;
    /// <summary>Markdown 阅读版宽：standard（820px）或 wide（1080px）。</summary>
    public string MarkdownMeasure { get; set; } = "standard";
    /// <summary>Markdown 笔记窗口记忆宽度（DIP，默认 960）。</summary>
    public int MarkdownWindowWidth { get; set; } = 960;
    /// <summary>Markdown 笔记窗口记忆高度（DIP，默认 680）。</summary>
    public int MarkdownWindowHeight { get; set; } = 680;
    /// <summary>Markdown 笔记窗口上次关闭/隐藏前是否处于最大化状态。</summary>
    public bool MarkdownWindowMaximized { get; set; }
    /// <summary>密码库空闲自动锁定分钟数；0 表示不按空闲时间锁定（锁屏/睡眠仍会锁）。</summary>
    public int VaultLockMinutes { get; set; } = 5;
    /// <summary>是否允许浏览器扩展经本机管道请求凭据（关联确认仍在库内逐个批准）。</summary>
    public bool VaultBrowserIntegration { get; set; }
    public string VaultHotkey { get; set; } = DefaultVaultHotkey;
    public int RetentionDays { get; set; } = 30;
    public bool Paused { get; set; }
    public bool RunAtStartup { get; set; }
    public bool SaveScreenshots { get; set; }
    public bool RecordTerminals { get; set; }
    public string SaveFolder { get; set; } = "";
    public List<string> IgnoredProcesses { get; set; } = [];
    public bool ShowOsd { get; set; } = true;
    public string OsdDisplay { get; set; } = "Primary";
    public bool OsdHideOnCapture { get; set; } = true;
    public string MultiMonitorCaptureMode { get; set; } = "Auto";

    /// <summary>浅拷贝设置并在新副本上独立复制列表，避免写盘或局部修改污染当前生效快照。</summary>
    public AppSettings Clone() => new()
    {
        RegionHotkey = RegionHotkey,
        HistoryHotkey = HistoryHotkey,
        MarkdownHotkey = MarkdownHotkey,
        LastMarkdownPath = LastMarkdownPath,
        RecentMarkdown = RecentMarkdown is null ? [] : [.. RecentMarkdown],
        MarkdownFontSize = MarkdownFontSize,
        MarkdownMeasure = MarkdownMeasure,
        MarkdownWindowWidth = MarkdownWindowWidth,
        MarkdownWindowHeight = MarkdownWindowHeight,
        MarkdownWindowMaximized = MarkdownWindowMaximized,
        VaultLockMinutes = VaultLockMinutes,
        VaultBrowserIntegration = VaultBrowserIntegration,
        VaultHotkey = VaultHotkey,
        RetentionDays = RetentionDays,
        Paused = Paused,
        RunAtStartup = RunAtStartup,
        SaveScreenshots = SaveScreenshots,
        RecordTerminals = RecordTerminals,
        SaveFolder = SaveFolder,
        IgnoredProcesses = IgnoredProcesses is null ? [] : [.. IgnoredProcesses],
        ShowOsd = ShowOsd,
        OsdDisplay = OsdDisplay,
        OsdHideOnCapture = OsdHideOnCapture,
        MultiMonitorCaptureMode = MultiMonitorCaptureMode,
    };
}
