using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Jietu;

/// <summary>
/// C# ↔ 宿主页的唯一通道。
///
/// 这个类是整块模块里唯一允许跨语言的地方，所以规则收得很紧：
/// ① 所有进出都是 EditorWire 一条 JSON 线格式，别处不许再写 postMessage；
/// ② 未就绪（页面没报 ready）之前不下发内容，setMarkdown 先排队，避免"内容发过去时编辑器还没建好"；
/// ③ 链接点击一律拦下交 C# 判断——绝不让 WebView2 直接导航，否则一次误点就把整个编辑现场冲掉；
/// ④ 白屏/渲染进程崩溃要有明确文案，不能只留一块空白让用户猜。
/// </summary>
internal sealed class EditorBridge
{
    private readonly WebView2 _view;
    private bool _ready;
    private bool _sentDocumentSinceReady;
    private (string Text, bool ReadOnly, bool PreserveScroll)? _pendingDocument;

    /// <summary>当前文档所在目录：笔记里的相对路径图片（<c>![](img/a.png)</c>）靠它解析到磁盘。</summary>
    private string? _documentFolder;

    /// <summary>等待页面回传全文/渲染 HTML 的调用方（同一时刻只保留一个，后来的顶掉前一个）。</summary>
    private TaskCompletionSource<string>? _textWaiter;
    private TaskCompletionSource<string>? _htmlWaiter;

    public EditorBridge(WebView2 view)
    {
        _view = view;
    }

    /// <summary>页面与 Vditor 初始化完成（payload 为当时的完整内容）。</summary>
    public event Action<string>? Ready;

    /// <summary>用户编辑后的全文。调用方负责节流与内容比对。</summary>
    public event Action<string>? Changed;

    /// <summary>页面内 Ctrl+S 或工具栏保存。</summary>
    public event Action? SaveRequested;

    /// <summary>点了链接；只允许 http/https，其余由调用方丢弃。</summary>
    public event Action<string>? LinkRequested;

    /// <summary>需要显示给用户的失败原因（启动失败、白屏、渲染进程崩溃）。</summary>
    public event Action<string>? Failed;

    /// <summary>
    /// 页面脚本抛出的异常（Vditor 内部错误、我们自己的 JS 笔误）。
    /// 与 <see cref="Failed"/> 分开：脚本里一个小异常不该把整个编辑器换成降级页，
    /// 内容还在、用户还在打字，只把原因记进日志/状态条就够了。
    /// </summary>
    public event Action<string>? PageError;

    /// <summary>页面内按 F8/F9 切换了专注 / 大纲：宿主按钮要跟着改状态，否则两处会打架。</summary>
    public event Action<string>? UiStateChanged;

    /// <summary>用户粘贴或拖入图片：由宿主落盘并回插相对路径链接。</summary>
    public event Action<string, byte[]>? ImagePasteRequested;

    /// <summary>用户在外部变更提示条点击「重新加载」。</summary>
    public event Action? ReloadExternalRequested;

    /// <summary>WebView2 的用户数据目录：放在数据目录下，避免绿色版在 exe 旁边生成 EBWebView。</summary>
    private static string UserDataFolder => Path.Combine(AppPaths.Root, "webview");

    /// <summary>未命名草稿的图片临时宿主目录（img/ 相对路径映射到这里）。</summary>
    internal static string DraftImageHostFolder => Path.Combine(AppPaths.Root, "markdown-draft");

    public bool IsReady => _ready;

    /// <summary>
    /// 告诉桥"当前文档在哪个目录"，笔记里的相对路径图片就能显示出来。
    ///
    /// 做法是拦截宿主页发出的图片请求（<c>https://snapflow.local/vditor-host/img/a.png</c>），
    /// 从磁盘读出来喂回去——**不改 DOM**：Vditor 的 IR 模式是从 DOM 反推 Markdown 的，
    /// 往 <c>img.src</c> 里写绝对地址会把改写后的 URL 存回用户的文件里。
    /// </summary>
    public void SetDocumentFolder(string? folder) => _documentFolder = folder;

    /// <summary>本地图片大小上限：再大就不喂给 WebView2（多半是误当成图片的巨型文件）。</summary>
    private const long MaxLocalImageBytes = 32L * 1024 * 1024;

    /// <summary>宿主页下所有相对路径图片请求的匹配前缀。</summary>
    private static string HostImagePrefix => $"https://{EditorAssets.VirtualHost}/{EditorAssets.HostFolder}/";

    /// <summary>只服务图片类型：绝不把用户目录里的 .html/.js 喂进受信任的虚拟域（那等于给了脚本执行权）。</summary>
    private static string? ImageMimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".avif" => "image/avif",
        ".svg" => "image/svg+xml",
        _ => null,
    };

    /// <summary>
    /// 启动 WebView2、映射虚拟域名、导航到宿主页。
    /// 返回 false 表示已经通过 <see cref="Failed"/> 报告了原因，调用方直接显示降级页即可。
    /// </summary>
    public async Task<bool> LoadAsync()
    {
        var missing = EditorAssets.MissingFiles();
        if (missing.Count > 0)
        {
            Failed?.Invoke("编辑器资源缺失，无法启动：" + string.Join("、", missing)
                + "\n请确认程序目录下 Assets\\vditor 与 Assets\\vditor-host 完整（杀毒软件与同步盘有时会搬走它们）。");
            return false;
        }

        try
        {
            // 数据目录必须挪走：WebView2 默认在 exe 同级建 EBWebView，无包应用装进
            // Program Files 后那个目录不可写，浏览器进程会直接起不来。
            // 用官方支持的环境变量覆盖默认值，必须在环境创建之前设置。
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", UserDataFolder);
            await _view.EnsureCoreWebView2Async(null);

            var core = _view.CoreWebView2;
            if (core is null)
            {
                Failed?.Invoke("WebView2 初始化没有返回核心对象。这台机器可能没有安装 WebView2 运行时。");
                return false;
            }

            // 虚拟域名 → 本地 Assets 目录。这一步让所有 https://snapflow.local/... 的资源
            // 直接从磁盘读，断网可用，且不需要关闭任何浏览器安全开关。
            core.SetVirtualHostNameToFolderMapping(
                EditorAssets.VirtualHost,
                EditorAssets.WebRoot,
                CoreWebView2HostResourceAccessKind.Allow);

            var settings = core.Settings;
            settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.IsStatusBarEnabled = false;
            // 这两项必须保持开启：关掉会连带禁掉 Ctrl+C/Ctrl+V 与右键粘贴。
            settings.AreBrowserAcceleratorKeysEnabled = true;
            settings.AreDefaultContextMenusEnabled = true;

            core.WebMessageReceived += OnWebMessage;
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += OnProcessFailed;

            // 笔记里的相对路径图片（![](img/a.png)）会解析成宿主页下的地址，
            // 虚拟域映射里没有这些文件，默认就是 404。这里只拦图片请求，自己从磁盘喂。
            core.AddWebResourceRequestedFilter(HostImagePrefix + "*", CoreWebView2WebResourceContext.Image);
            core.WebResourceRequested += OnWebResourceRequested;

            // 虚拟域映射的内容会进 WebView2 的 HTTP 缓存，且用户数据目录跨进程保留——
            // 升级后 index.html 变了页面却还是旧的，排查起来极其费劲。
            // 用宿主页的修改时间做 cache-busting：文件没变时 URL 稳定（缓存照常生效），变了立刻失效。
            core.Navigate(HostUrlWithVersion());
            return true;
        }
        catch (Exception ex)
        {
            _ready = false;
            Log.Error("Markdown 编辑器启动失败：" + ex);
            Failed?.Invoke(DescribeStartupFailure(ex));
            return false;
        }
    }

    /// <summary>下发全文（打开文件 / 切换文档时用）。未就绪时先排队并保留 readOnly/preserveScroll。</summary>
    public void SetMarkdown(string text, bool readOnly = false, bool preserveScroll = false)
    {
        if (!_ready)
        {
            _pendingDocument = (text, readOnly, preserveScroll);
            return;
        }

        _pendingDocument = null;
        _sentDocumentSinceReady = true;
        if (!readOnly && !preserveScroll)
        {
            Post("setMarkdown", text);
            return;
        }

        var payload = JsonSerializer.Serialize(new { text, readOnly, preserveScroll });
        Post("loadDocument", payload);
    }

    /// <summary>隐藏前把宿主页重置回空白阅读态，但不自动进入编辑或触发懒加载 index.min.js。</summary>
    public void ResetToIdle()
    {
        if (!_ready)
        {
            _pendingDocument = null;
            return;
        }

        _pendingDocument = null;
        _sentDocumentSinceReady = true;
        Post("loadDocument", "{\"text\":\"\",\"readOnly\":false,\"preserveScroll\":false,\"autoEdit\":false}");
    }

    public void SetReaderPrefs(int fontSize, string measure)
    {
        if (!_ready)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new { fontSize, measure });
        Post("setReaderPrefs", payload);
    }

    public void NotifyExternalChanged(bool show)
    {
        if (!_ready)
        {
            return;
        }

        Post("externalChanged", show ? "show" : "clear");
    }

    public void SetTheme(bool dark)
    {
        if (!_ready)
        {
            // 主题由调用方在 Ready 事件里补发一次，这里不排队。
            return;
        }

        Post("setTheme", dark ? "dark" : "light");
    }

    public void InsertMarkdown(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return;
        }

        Post("insertMarkdown", markdown);
    }

    /// <summary>窗口长时间隐藏且无未保存更改时挂起浏览器渲染进程，释放后台内存。</summary>
    public async Task<bool> TrySuspendAsync()
    {
        try
        {
            var core = _view.CoreWebView2;
            if (core is null || core.IsSuspended)
            {
                return false;
            }

            return await core.TrySuspendAsync();
        }
        catch (Exception ex)
        {
            Log.Info("挂起 Markdown WebView2 失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>窗口重新唤出时确保渲染进程处于唤醒状态。</summary>
    public void ResumeIfSuspended()
    {
        try
        {
            var core = _view.CoreWebView2;
            if (core is { IsSuspended: true })
            {
                core.Resume();
            }
        }
        catch (Exception ex)
        {
            Log.Info("唤醒 Markdown WebView2 失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 向页面要一次"此刻的全文"。
    ///
    /// 键入是节流上报的（页面侧 140 ms 合并），所以保存/关闭前必须主动拉一次最新内容，
    /// 否则"打完最后一个字立刻按 Ctrl+S"会把上一版写进磁盘——这类丢字最难复现也最伤人。
    /// 页面在 <paramref name="timeoutMs"/> 内没回应就返回 null，调用方拿内存里的文本兜底：
    /// 等不到回应只该退化成"可能少最后几个字"，绝不该让保存卡住。
    /// </summary>
    public Task<string?> RequestTextAsync(int timeoutMs = 600)
    {
        if (!_ready)
        {
            return Task.FromResult<string?>(null);
        }

        var waiter = BeginWaiter(ref _textWaiter, "getText");
        return AwaitWaiterAsync(waiter, () => Interlocked.CompareExchange(ref _textWaiter, null, waiter), timeoutMs);
    }

    public Task<string?> RequestHtmlAsync(int timeoutMs = 1000)
    {
        if (!_ready)
        {
            return Task.FromResult<string?>(null);
        }

        var waiter = BeginWaiter(ref _htmlWaiter, "getHtml");
        return AwaitWaiterAsync(waiter, () => Interlocked.CompareExchange(ref _htmlWaiter, null, waiter), timeoutMs);
    }

    public async Task<bool> ExportPdfAsync(string pdfPath)
    {
        if (!_ready)
        {
            return false;
        }

        try
        {
            ResumeIfSuspended();
            var core = _view.CoreWebView2;
            if (core is null)
            {
                return false;
            }

            var printSettings = core.Environment.CreatePrintSettings();
            printSettings.ShouldPrintHeaderAndFooter = false;
            printSettings.ShouldPrintBackgrounds = false;
            return await core.PrintToPdfAsync(pdfPath, printSettings);
        }
        catch (Exception ex)
        {
            Log.Error("导出 Markdown PDF 失败：" + ex.Message);
            return false;
        }
    }

    private TaskCompletionSource<string> BeginWaiter(ref TaskCompletionSource<string>? slot, string command)
    {
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref slot, waiter);
        previous?.TrySetCanceled();
        Post(command);
        return waiter;
    }

    private static async Task<string?> AwaitWaiterAsync(
        TaskCompletionSource<string> waiter,
        Action clearIfSame,
        int timeoutMs)
    {
        var completed = await Task.WhenAny(waiter.Task, Task.Delay(timeoutMs));
        clearIfSame();
        return completed == waiter.Task && waiter.Task.IsCompletedSuccessfully ? waiter.Task.Result : null;
    }

    public void Ping() => Post("ping");

    public void Post(string type, string payload = "")
    {
        if (!_ready)
        {
            return;
        }

        try
        {
            var core = _view.CoreWebView2;
            if (core is { IsSuspended: true })
            {
                core.Resume();
            }

            core?.PostWebMessageAsString(EditorWire.Serialize(type, payload));
        }
        catch (Exception ex)
        {
            // 页面正在销毁/导航期间发消息会抛，属于正常时序，记一笔即可。
            Log.Info("向 Markdown 编辑器发送消息失败（" + type + "）：" + ex.Message);
        }
    }

    /// <summary>窗口关闭前解绑，避免 WebView2 生命周期比事件处理长导致回调打到已关闭的窗口。</summary>
    public void Detach()
    {
        // 解绑后不会再有回调，正在等全文/HTML 的调用方要立刻放行，不能干等超时。
        Interlocked.Exchange(ref _textWaiter, null)?.TrySetCanceled();
        Interlocked.Exchange(ref _htmlWaiter, null)?.TrySetCanceled();
        try
        {
            var core = _view.CoreWebView2;
            if (core is null)
            {
                return;
            }

            core.WebMessageReceived -= OnWebMessage;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.ProcessFailed -= OnProcessFailed;
            core.WebResourceRequested -= OnWebResourceRequested;
        }
        catch (Exception ex)
        {
            Log.Info("解绑 Markdown 编辑器事件失败：" + ex.Message);
        }
    }

    private void OnWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        string? raw = null;
        try
        {
            raw = args.TryGetWebMessageAsString();
        }
        catch (Exception)
        {
            // 页面发来的不是字符串（理论上不该发生），交给 Parse 的空值分支处理。
        }

        var message = EditorWire.Parse(raw);
        if (message is null)
        {
            Log.Info("Markdown 编辑器上报了一条无法解析的消息");
            return;
        }

        switch (message.Type)
        {
            case "ready":
                _ready = true;
                _sentDocumentSinceReady = false;
                var queued = _pendingDocument;
                _pendingDocument = null;
                Ready?.Invoke(message.Payload);
                if (!_sentDocumentSinceReady && queued is { } doc)
                {
                    SetMarkdown(doc.Text, doc.ReadOnly, doc.PreserveScroll);
                }

                break;

            case "change":
                Changed?.Invoke(message.Payload);
                break;

            case "save":
                SaveRequested?.Invoke();
                break;

            case "openLink":
                LinkRequested?.Invoke(message.Payload);
                break;

            case "error":
                Log.Error("Markdown 编辑器报告错误：" + message.Payload);
                PageError?.Invoke(message.Payload);
                break;

            case "pong":
                break;

            case "text":
                // RequestTextAsync 的回包；没有等待者时直接丢掉（手动 postDebug 之类）。
                Interlocked.Exchange(ref _textWaiter, null)?.TrySetResult(message.Payload);
                break;

            case "html":
                Interlocked.Exchange(ref _htmlWaiter, null)?.TrySetResult(message.Payload);
                break;

            case "uiState":
                UiStateChanged?.Invoke(message.Payload);
                break;

            case "pasteImage":
                HandlePasteImage(message.Payload);
                break;

            case "reloadExternal":
                ReloadExternalRequested?.Invoke();
                break;

            default:
                // 未知类型也把内容记下来：排查页面侧问题时这是唯一能拿到现场的地方。
                var brief = message.Payload is { Length: > 1500 } ? message.Payload[..1500] : message.Payload;
                Log.Info("Markdown 编辑器发来未知消息类型：" + message.Type + " → " + brief);
                break;
        }
    }

    private void HandlePasteImage(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "image.png" : "image.png";
            var data = root.TryGetProperty("data", out var dataEl) ? dataEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(data) || data.Length > 28 * 1024 * 1024)
            {
                return;
            }

            var bytes = Convert.FromBase64String(data);
            if (bytes.Length == 0 || bytes.Length > MarkdownFileStore.MaxPastedImageBytes)
            {
                return;
            }

            ImagePasteRequested?.Invoke(name, bytes);
        }
        catch (Exception ex)
        {
            Log.Info("解析粘贴图片失败：" + ex.Message);
        }
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (args.IsSuccess)
        {
            return;
        }

        // 页面没了，之前的 ready 状态必须作废：否则保存时还会去要全文，白等一个超时。
        _ready = false;
        Log.Error("Markdown 宿主页加载失败：" + args.WebErrorStatus);
        Failed?.Invoke("编辑器页面加载失败（" + args.WebErrorStatus + "）。"
            + "常见原因是程序目录下的 Assets\\vditor 资源不完整，或被安全软件拦截。");
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        _ready = false;
        Log.Error("Markdown 编辑器渲染进程异常：" + args.ProcessFailedKind);
        Failed?.Invoke("编辑器渲染进程异常（" + args.ProcessFailedKind + "）。内容仍在，请尝试重新打开本文档。");
    }

    /// <summary>
    /// 把宿主页下的图片请求落到当前文档目录。
    /// 相对路径按文档目录解析；写成绝对路径（<c>C:/pics/a.png</c>）的也放行——
    /// 但只放行图片类型且有大小上限，页面拿不到任何可执行内容。
    /// </summary>
    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var isDraft = string.IsNullOrEmpty(_documentFolder);
        var folder = isDraft ? DraftImageHostFolder : _documentFolder!;

        string relative;
        try
        {
            var uri = new Uri(args.Request.Uri);
            var prefix = "/" + EditorAssets.HostFolder + "/";
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }

            relative = path[prefix.Length..];
        }
        catch (Exception ex)
        {
            Log.Info("解析 Markdown 图片请求失败：" + ex.Message);
            return;
        }

        if (relative.Length == 0 || relative.Contains('\0'))
        {
            return;
        }

        // 未命名笔记仅允许从草稿 img/ 目录加载图片，避免读取草稿根目录的元数据文件。
        if (isDraft && !relative.StartsWith("img/", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch
        {
            return;
        }

        // 相对路径不允许越出文档目录（../ 逃逸）；绝对路径本身是用户写进笔记的，不受此限。
        if (!Path.IsPathRooted(relative))
        {
            var root = Path.GetFullPath(folder);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
            {
                root += Path.DirectorySeparatorChar;
            }

            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                Log.Info("Markdown 图片请求越出文档目录，已拒绝：" + relative);
                return;
            }
        }

        var mime = ImageMimeFor(full);
        if (mime is null || !File.Exists(full))
        {
            return;
        }

        try
        {
            var info = new FileInfo(full);
            if (info.Length > MaxLocalImageBytes)
            {
                Log.Info("Markdown 图片过大，未载入：" + full);
                return;
            }

            // 用 MemoryStream 而不是 FileStream：响应期间流必须一直可读，
            // 而我们没有"响应发完了"的事件可以安全地 Dispose 文件句柄。
            var stream = new MemoryStream(File.ReadAllBytes(full), writable: false);
            args.Response = sender.Environment.CreateWebResourceResponse(
                stream.AsRandomAccessStream(),
                200,
                "OK",
                "Content-Type: " + mime + "\r\nCache-Control: no-cache");
        }
        catch (Exception ex)
        {
            Log.Info("载入 Markdown 本地图片失败：" + full + " → " + ex.Message);
        }
    }

    /// <summary>宿主页地址，带按文件修改时间生成的版本参数，避免 WebView2 缓存旧页面。</summary>
    private static string HostUrlWithVersion()
    {
        var stamp = "0";
        try
        {
            stamp = File.GetLastWriteTimeUtc(EditorAssets.HostFile).Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            // 拿不到时间戳就用固定值：最坏情况等于没有 busting，不影响启动。
        }

        return EditorAssets.HostUrl + "?v=" + stamp;
    }

    private static string DescribeStartupFailure(Exception exception)    {
        var message = exception.Message;

        // 没有 WebView2 运行时的机器上，CreateAsync 抛的是 COM 异常，文案里几乎看不出原因。
        if (exception is COMException or TypeInitializationException
            || message.Contains("WebView2", StringComparison.OrdinalIgnoreCase))
        {
            return "无法启动 WebView2：" + message
                + "\n这台机器可能没装 Microsoft Edge WebView2 运行时。安装后重试即可，其它功能不受影响。";
        }

        return "编辑器启动失败：" + message;
    }
}
