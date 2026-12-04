using System.Text.RegularExpressions;

namespace Jietu.Tests;

/// <summary>
/// 离线资源的守门测试。这一层最容易出的不是逻辑 bug，而是"资源漏拷"：
/// 开发机上一切正常（dist 目录还在），打包出来的便携包里少了某个文件，
/// 用户那边就变成"编辑器能打开、样式全丢"——而且这种问题在日志里几乎看不出来。
/// 所以这里把三件事钉死：
/// ① 必需文件清单必须全部落地；
/// ② 宿主页不许出现任何公网地址（断网即白板）；
/// ③ 宿主页引用了的本地资源，磁盘上必须真的存在。
/// </summary>
public sealed class EditorAssetsTests
{
    private static string ReadHostHtml() => File.ReadAllText(EditorAssets.HostFile);

    [Fact]
    public void RequiredAssets_AreAllPresent()
    {
        var missing = EditorAssets.MissingFiles();

        Assert.True(missing.Count == 0, "缺少必需资源：" + string.Join("、", missing));
        Assert.True(Directory.Exists(EditorAssets.DistRoot), "dist 目录不存在：" + EditorAssets.DistRoot);
        Assert.True(File.Exists(EditorAssets.HostFile), "宿主页不存在：" + EditorAssets.HostFile);
    }

    [Fact]
    public void HostHtml_OnlyReferencesLocalAssets()
    {
        var html = ReadHostHtml();

        Assert.DoesNotContain("unpkg.com", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("jsdelivr", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://snapflow.local/vditor/dist/index.min.js", html);
        Assert.Contains("https://snapflow.local/vditor/dist/index.css", html);
        Assert.Contains("cdn: CDN", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HostHtml_EveryReferencedFileExistsOnDisk()
    {
        var referenced = EditorAssets.ReferencedDistPaths(ReadHostHtml());

        Assert.NotEmpty(referenced);
        foreach (var relative in referenced)
        {
            var diskPath = Path.Combine(EditorAssets.DistRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(diskPath), "宿主页引用了不存在的文件：" + relative);
        }
    }

    [Fact]
    public void HostHtml_DefaultsToLightAndIr()
    {
        var html = ReadHostHtml();

        Assert.Contains("var THEME = \"light\";", html);
        Assert.Contains("var MODE = \"ir\";", html);
        // 缓存必须关掉：Vditor 自己的 localStorage 缓存会和宿主的保存/草稿互相覆盖。
        Assert.Contains("cache: { enable: false }", html);
    }

    [Fact]
    public void HostHtml_HasBalancedTags()
    {
        // 宿主页是手写 HTML，少一个 </script> 会让整页静默失效（浏览器只报一句语法错）。
        var html = ReadHostHtml();
        var opens = Regex.Matches(html, "<script", RegexOptions.IgnoreCase).Count;
        var closes = Regex.Matches(html, "</script>", RegexOptions.IgnoreCase).Count;

        Assert.Equal(opens, closes);

        var styleOpens = Regex.Matches(html, "<style", RegexOptions.IgnoreCase).Count;
        var styleCloses = Regex.Matches(html, "</style>", RegexOptions.IgnoreCase).Count;
        Assert.Equal(styleOpens, styleCloses);
    }

    [Fact]
    public void Cdn_IsNeverAnExternalHost()
    {
        Assert.StartsWith("https://snapflow.local/", EditorAssets.Cdn, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", EditorAssets.Cdn.Replace("https://", "", StringComparison.Ordinal));
    }
}
