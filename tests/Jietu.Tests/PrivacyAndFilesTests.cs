using System.Net;

namespace Jietu.Tests;

public sealed class SensitiveForegroundTests
{
    [Fact]
    public void RecognizesPasswordManagers()
    {
        Assert.True(SensitiveForeground.IsSensitiveProcess("KeePass.exe"));
        Assert.False(SensitiveForeground.IsSensitiveProcess("notepad.exe"));
    }

    [Fact]
    public void TerminalsBlockedByDefault_CanOptIn()
    {
        try
        {
            Assert.True(SensitiveForeground.IsTerminal("WindowsTerminal.exe"));
            Assert.False(SensitiveForeground.IsSensitiveProcess("WindowsTerminal.exe"));
            Assert.True(SensitiveForeground.BlocksProcess("cmd.exe"));

            SensitiveForeground.SetRecordTerminals(true);
            Assert.False(SensitiveForeground.BlocksProcess("cmd.exe"));
        }
        finally
        {
            // 全局开关必须复位，避免影响并行执行的其他测试。
            SensitiveForeground.SetRecordTerminals(false);
        }
    }

    [Fact]
    public void UserIgnoredListCoversRenamedProcess()
    {
        try
        {
            // 微信 3.x 是 WeChat.exe，4.x 是 Weixin.exe：排一个必须同时挡住另一个。
            SensitiveForeground.SetIgnored(ProcessNames.Parse("wechat.exe"));
            Assert.True(SensitiveForeground.IsUserIgnored("Weixin.exe"));
            Assert.False(SensitiveForeground.IsUserIgnored("notepad.exe"));

            SensitiveForeground.SetIgnored(ProcessNames.Parse(@"C:\Program Files\Tencent\Weixin\Weixin.exe"));
            Assert.True(SensitiveForeground.IsUserIgnored("WeChat.exe"));
        }
        finally
        {
            SensitiveForeground.SetIgnored([]);
        }
    }
}

public sealed class ProcessNamesTests
{
    [Theory]
    [InlineData("notepad", "notepad.exe")]
    [InlineData("  Notepad.EXE  ", "Notepad.EXE")]
    [InlineData(@"""C:\Windows\system32\notepad.exe""", "notepad.exe")]
    [InlineData(@"D:/Apps/Foo Bar/foo.exe", "foo.exe")]
    public void NormalizeOneAcceptsPathsQuotesAndMissingSuffix(string raw, string expected)
    {
        Assert.Equal(expected, ProcessNames.NormalizeOne(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\Windows\")]
    public void NormalizeOneRejectsEmptyInput(string raw)
    {
        Assert.Equal("", ProcessNames.NormalizeOne(raw));
    }

    [Fact]
    public void AliasNamesCollapseIntoOneEntry()
    {
        var list = ProcessNames.Normalize(["WeChat.exe", "weixin.exe", "notepad", "NOTEPAD.exe"]);
        Assert.Equal(["WeChat.exe", "notepad.exe"], list);
    }

    [Fact]
    public void CoveredByUnderstandsAliases()
    {
        Assert.True(ProcessNames.CoveredBy(["wechat.exe"], "Weixin.exe"));
        Assert.False(ProcessNames.CoveredBy(["wechat.exe"], "notepad.exe"));
    }
}

public sealed class ScreenshotFilesTests
{
    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "jietu-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void PurgeSaved_DeletesOnlyStaleAppNamedFiles()
    {
        var dir = TempDir();
        try
        {
            var stale = Path.Combine(dir, "SnapFlow-20200101-000000.png");
            File.WriteAllText(stale, "x");
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-40));

            var fresh = Path.Combine(dir, "SnapFlow-20990101-000000.png");
            File.WriteAllText(fresh, "x");

            var userStale = Path.Combine(dir, "我的备份.png");
            File.WriteAllText(userStale, "x");
            File.SetLastWriteTimeUtc(userStale, DateTime.UtcNow.AddDays(-40));

            var wrongShape = Path.Combine(dir, "SnapFlow-笔记.png");
            File.WriteAllText(wrongShape, "x");
            File.SetLastWriteTimeUtc(wrongShape, DateTime.UtcNow.AddDays(-40));

            var removed = ScreenshotFiles.PurgeSaved(dir, 30);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(userStale));
            Assert.True(File.Exists(wrongShape));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PurgeSaved_MissingFolder_ReturnsZero()
    {
        var missing = Path.Combine(Path.GetTempPath(), "jietu-tests-missing-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(0, ScreenshotFiles.PurgeSaved(missing, 30));
    }

    [Fact]
    public void PurgeSaved_ClampsRetentionDays()
    {
        // days 传入非法值（0/负数）时按 1 天计算，不应抛异常。
        var dir = TempDir();
        try
        {
            Assert.Equal(0, ScreenshotFiles.PurgeSaved(dir, 0));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
