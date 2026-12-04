using System.Text.RegularExpressions;

namespace Jietu;

/// <summary>
/// Markdown 编辑器静态资源的定位与自检。
///
/// 两件必须做对的事：
/// ① 离线：Vditor 默认从 unpkg CDN 按需拉 lute / highlight / 主题，断网就是空编辑器。
///    这里把 cdn 指到本地虚拟域（https://snapflow.local/vditor），WebView2 通过
///    SetVirtualHostNameToFolderMapping 把 exe 目录下的 Assets 映射成这个域名——
///    不用 file://（file:// 的 origin 是 null，按需 fetch 会被同源策略拦），
///    更不能靠 --disable-web-security 这种把安全门拆掉的办法。
/// ② 目录形状：Vditor 内部按 <c>${cdn}/dist/js/...</c> 拼路径，所以 Assets 下必须保留
///    vditor/dist/ 这一层；少了 dist，所有按需资源 404，表现为"编辑器能开但样式全丢"。
///
/// 宿主页是仓库里的静态文件（Assets/vditor-host/index.html），主题与模式由 C# 通过
/// postMessage 下发——页面本身不含任何业务逻辑，所有内容进出都由 EditorBridge 收口。
/// </summary>
internal static class EditorAssets
{
    /// <summary>虚拟域名。只在本进程的 WebView2 里有效，不占用真实域名。</summary>
    public const string VirtualHost = "snapflow.local";

    /// <summary>Vditor 的 cdn 前缀：与虚拟域映射的目录（Assets）配合使用。</summary>
    public static string Cdn => $"https://{VirtualHost}/vditor";

    /// <summary>宿主页所在目录（相对 Assets）。</summary>
    public const string HostFolder = "vditor-host";

    /// <summary>宿主页 URL：必须走虚拟域，不能用 file:// 或 NavigateToString。</summary>
    public static string HostUrl => $"https://{VirtualHost}/{HostFolder}/index.html";

    /// <summary>宿主页磁盘路径。</summary>
    public static string HostFile => Path.Combine(WebRoot, HostFolder, "index.html");

    private const string DistIndex = "vditor/dist/index.min.js";

    /// <summary>
    /// 必须存在才能启动编辑器的文件。清单短是有意的：只列"少了就必然出问题"的，
    /// 其余（emoji、公式字体）属于可选增强，缺了只是功能变少，不至于白屏。
    /// </summary>
    private static readonly string[] RequiredFiles =
    [
        "vditor-host/index.html",
        "vditor-host/styles/tokens.css",
        "vditor-host/styles/typography.css",
        "vditor-host/styles/chrome.css",
        "vditor-host/styles/print.css",
        "vditor-host/js/bridge.js",
        "vditor-host/js/frontmatter.js",
        "vditor-host/js/reader.js",
        "vditor-host/js/editor.js",
        "vditor-host/js/outline.js",
        "vditor-host/js/search.js",
        "vditor-host/js/lightbox.js",
        "vditor-host/js/main.js",
        "vditor/dist/index.min.js",
        "vditor/dist/index.css",
        "vditor/dist/method.min.js",
        "vditor/dist/js/lute/lute.min.js",
        "vditor/dist/js/icons/material.js",
        "vditor/dist/js/i18n/zh_CN.js",
        "vditor/dist/js/highlight.js/highlight.min.js",
        // 高亮链路是"先加载 highlight.min.js，再加载 third-languages.js，然后才逐块高亮"。
        // 少了这个文件，第二个脚本 404 会让整条链静默断掉——表现为代码块永远没有颜色，
        // 而编辑器其它部分一切正常，日志里也看不出任何异常。所以它必须在守卫清单里。
        "vditor/dist/js/highlight.js/third-languages.js",
        "vditor/dist/js/highlight.js/styles/github.min.css",
        "vditor/dist/css/content-theme/light.css",
        "vditor/dist/css/content-theme/dark.css",
    ];

    /// <summary>Assets 目录（虚拟域的根）。找不到时返回候选路径，便于把"缺目录"原样报给用户。</summary>
    public static string WebRoot { get; } = Locate();

    /// <summary>对应 https://snapflow.local/vditor/dist 的磁盘目录。</summary>
    public static string DistRoot => Path.Combine(WebRoot, "vditor", "dist");

    /// <summary>逐项列出缺失文件；空数组表示资源齐全。不要只返回一句"资源缺失"——
    /// 用户按文件名就能自己核对是不是杀软/同步盘删掉了某个文件。</summary>
    public static IReadOnlyList<string> MissingFiles()
    {
        var missing = new List<string>();
        foreach (var relative in RequiredFiles)
        {
            if (!File.Exists(Path.Combine(WebRoot, relative.Replace('/', Path.DirectorySeparatorChar))))
            {
                missing.Add(relative);
            }
        }

        return missing;
    }

    /// <summary>从宿主页里抽出所有本地资源引用，供测试核对"引用了但没拷进来"。</summary>
    internal static IReadOnlyList<string> ReferencedDistPaths(string html)
    {
        var matches = Regex.Matches(html, Regex.Escape(Cdn) + @"/dist/([^""'\s<>]+)");
        var list = new List<string>();
        foreach (Match match in matches)
        {
            if (match.Success && match.Groups.Count > 1)
            {
                list.Add(match.Groups[1].Value);
            }
        }

        return list;
    }

    /// <summary>
    /// 先找 exe 同级的 Assets（正式安装/便携包都长这样）；找不到再沿目录向上找仓库里的
    /// src/Jietu/Assets —— 这一条只为开发与单元测试服务，产线路径永远是第一种。
    /// </summary>
    private static string Locate()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "Assets");
        if (File.Exists(Path.Combine(direct, DistIndex.Replace('/', Path.DirectorySeparatorChar))))
        {
            return direct;
        }

        DirectoryInfo? cursor = new(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && cursor is not null; i++, cursor = cursor.Parent)
        {
            var candidate = Path.Combine(cursor.FullName, "src", "Jietu", "Assets");
            if (File.Exists(Path.Combine(candidate, DistIndex.Replace('/', Path.DirectorySeparatorChar))))
            {
                return candidate;
            }
        }

        return direct;
    }
}
