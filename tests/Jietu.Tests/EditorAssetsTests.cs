using System.Text.RegularExpressions;

namespace Jietu.Tests;

/// <summary>
/// 离线资源的守门测试。这一层最容易出的不是逻辑 bug，而是"资源漏拷"与"误引入公网脚本"：
/// 打包出来的便携包里少了某个文件，用户那边就变成白屏或样式丢失；
/// 因此对 vditor-host 下的全部 HTML/CSS/JS 模块做完整性与离线化校验。
/// </summary>
public sealed class EditorAssetsTests
{
    private static string HostDir => Path.Combine(EditorAssets.WebRoot, EditorAssets.HostFolder);

    private static string ReadHostHtml() => File.ReadAllText(EditorAssets.HostFile);

    private static IEnumerable<string> EnumerateHostFiles()
        => Directory.EnumerateFiles(HostDir, "*.*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                     || p.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                     || p.EndsWith(".css", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void RequiredAssets_AreAllPresent()
    {
        var missing = EditorAssets.MissingFiles();

        Assert.True(missing.Count == 0, "缺少必需资源：" + string.Join("、", missing));
        Assert.True(Directory.Exists(EditorAssets.DistRoot), "dist 目录不存在：" + EditorAssets.DistRoot);
        Assert.True(File.Exists(EditorAssets.HostFile), "宿主页不存在：" + EditorAssets.HostFile);
    }

    [Fact]
    public void HostFiles_OnlyReferenceLocalAssets()
    {
        foreach (var file in EnumerateHostFiles())
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain("unpkg.com", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("jsdelivr", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http://", content, StringComparison.OrdinalIgnoreCase);
        }

        var html = ReadHostHtml();
        Assert.Contains("https://snapflow.local/vditor/dist/method.min.js", html);
        Assert.Contains("https://snapflow.local/vditor/dist/index.css", html);
        Assert.Contains("./js/main.js", html);

        var editorJs = File.ReadAllText(Path.Combine(HostDir, "js", "editor.js"));
        Assert.Contains("/dist/index.min.js", editorJs);
        Assert.Contains("cdn: CDN", editorJs, StringComparison.Ordinal);
    }

    [Fact]
    public void HostFiles_EveryReferencedFileExistsOnDisk()
    {
        var allReferenced = new List<string>();
        foreach (var file in EnumerateHostFiles())
        {
            var content = File.ReadAllText(file);
            allReferenced.AddRange(EditorAssets.ReferencedDistPaths(content));
        }

        Assert.NotEmpty(allReferenced);
        foreach (var relative in allReferenced.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var diskPath = Path.Combine(EditorAssets.DistRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(diskPath), "宿主页模块引用了不存在的文件：" + relative);
        }
    }

    [Fact]
    public void HostFiles_DefaultsToLightAndReaderFirst()
    {
        var html = ReadHostHtml();
        var editorJs = File.ReadAllText(Path.Combine(HostDir, "js", "editor.js"));
        var mainJs = File.ReadAllText(Path.Combine(HostDir, "js", "main.js"));

        Assert.Contains("data-theme=\"light\"", html);
        Assert.Contains("readingMode: true", mainJs);
        Assert.Contains("mode: \"ir\"", editorJs);
        // 缓存必须关掉：Vditor 自己的 localStorage 缓存会和宿主的保存/草稿互相覆盖。
        Assert.Contains("cache: { enable: false }", editorJs);
    }

    [Fact]
    public void HostHtml_HasBalancedTags()
    {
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
