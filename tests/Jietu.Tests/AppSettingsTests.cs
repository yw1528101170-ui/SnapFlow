namespace Jietu.Tests;

public sealed class AppSettingsTests
{
    [Fact]
    public void Clone_CopiesAllFieldsAndDetachesCollections()
    {
        var original = new AppSettings
        {
            RunAtStartup = true,
            RegionHotkey = "Ctrl+Alt+S",
            HistoryHotkey = "Alt+H",
            VaultHotkey = "Alt+P",
            MarkdownHotkey = "Ctrl+Alt+M",
            SaveScreenshots = true,
            RecordTerminals = true,
            SaveFolder = @"C:\Shots",
            RetentionDays = 30,
            ShowOsd = false,
            OsdDisplay = "FollowCursor",
            OsdHideOnCapture = false,
            MultiMonitorCaptureMode = "Active",
            Paused = true,
            IgnoredProcesses = ["1password.exe"],
            VaultLockMinutes = 15,
            VaultBrowserIntegration = true,
            LastMarkdownPath = @"C:\Notes\a.md",
            RecentMarkdown = [@"C:\Notes\a.md", @"C:\Notes\b.md"],
            MarkdownFontSize = 18,
            MarkdownMeasure = "wide",
            MarkdownWindowWidth = 1100,
            MarkdownWindowHeight = 760,
            MarkdownWindowMaximized = true,
        };

        var copy = original.Clone();
        copy.Paused = false;
        copy.IgnoredProcesses.Add("keepass.exe");
        copy.RecentMarkdown.Add(@"C:\Notes\c.md");

        Assert.Equal(original.RegionHotkey, copy.RegionHotkey);
        Assert.Equal(original.HistoryHotkey, copy.HistoryHotkey);
        Assert.Equal(original.VaultHotkey, copy.VaultHotkey);
        Assert.Equal(original.MarkdownHotkey, copy.MarkdownHotkey);
        Assert.Equal(original.LastMarkdownPath, copy.LastMarkdownPath);
        Assert.Equal(original.MarkdownFontSize, copy.MarkdownFontSize);
        Assert.Equal(original.MarkdownMeasure, copy.MarkdownMeasure);
        Assert.Equal(original.MarkdownWindowWidth, copy.MarkdownWindowWidth);
        Assert.Equal(original.MarkdownWindowHeight, copy.MarkdownWindowHeight);
        Assert.Equal(original.MarkdownWindowMaximized, copy.MarkdownWindowMaximized);
        Assert.Equal(original.VaultLockMinutes, copy.VaultLockMinutes);
        Assert.Equal(original.VaultBrowserIntegration, copy.VaultBrowserIntegration);
        Assert.Equal(original.SaveScreenshots, copy.SaveScreenshots);
        Assert.Equal(original.RecordTerminals, copy.RecordTerminals);
        Assert.Equal(original.SaveFolder, copy.SaveFolder);
        Assert.Equal(original.RetentionDays, copy.RetentionDays);
        Assert.Equal(original.RunAtStartup, copy.RunAtStartup);
        Assert.Equal(original.ShowOsd, copy.ShowOsd);
        Assert.Equal(original.OsdDisplay, copy.OsdDisplay);
        Assert.Equal(original.OsdHideOnCapture, copy.OsdHideOnCapture);
        Assert.Equal(original.MultiMonitorCaptureMode, copy.MultiMonitorCaptureMode);
        Assert.True(original.Paused);
        Assert.Single(original.IgnoredProcesses);
        Assert.Equal(2, original.RecentMarkdown.Count);
    }
}
