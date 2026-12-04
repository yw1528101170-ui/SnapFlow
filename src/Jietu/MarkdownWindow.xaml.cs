using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;

namespace Jietu;

/// <summary>
/// Markdown 笔记窗口：单文档 + 最近一次打开/另存的位置，所见即所得编辑由 WebView2 里的 Vditor 负责。
///
/// 这一层只做四件事，别的都不许加进来（否则改样式就会碰坏保存）：
/// ① 生命周期：显隐、关闭前落盘、退出时强制放行；
/// ② 文件进出：打开/另存为/自动保存，全部经 MarkdownSession，不直接碰 IO；
/// ③ 脏标记与节流：键入只更新内存状态，空闲 2 秒才真正写盘；
/// ④ 降级：WebView2 起不来时给出可读的解释和下载入口，而不是一块白屏。
/// </summary>
public sealed partial class MarkdownWindow : Window
{
    private const string Untitled = "未命名";
    private const string RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    /// <summary>空闲多久算"停手了"再写盘。2 秒是打字节奏的自然间隙：再短会频繁写盘，再长丢字窗口变大。</summary>
    private static readonly TimeSpan AutoSaveIdle = TimeSpan.FromSeconds(2);

    /// <summary>崩溃草稿的落盘间隔。只在有未保存修改时写，所以"一直在打字"也不会频繁写盘。</summary>
    private static readonly TimeSpan DraftInterval = TimeSpan.FromSeconds(15);

    /// <summary>残稿保留时长：超过它说明用户早就另存或丢弃了，再弹"要不要恢复"只会误导。</summary>
    private static readonly TimeSpan DraftRetention = TimeSpan.FromDays(30);

    private readonly AppHost _host;
    private readonly MarkdownSession _session = new();
    private EditorBridge? _bridge;
    private DispatcherQueueTimer? _autoSave;
    private DispatcherQueueTimer? _draftTimer;
    private DispatcherQueueTimer? _metaTimer;
    private bool _open;
    private bool _allowClose;
    private string _lastLoadedText = string.Empty;

    /// <summary>当前文档所在目录：笔记里的相对路径图片靠它落到磁盘（见 <see cref="EditorBridge.SetDocumentFolder"/>）。</summary>
    private string? _documentFolder;

    /// <summary>页面还没就绪时先把内容存在这里，等 ready 后一次性下发。</summary>
    private string? _pendingText;
    /// <summary>检测到文件被外部改过时置位：暂停自动保存，等用户手动保存时再决定怎么处理。</summary>
    private bool _autoSaveSuspended;

    /// <summary>
    /// 「接着上次的笔记」只做一次（每次唤起窗口后重置）。
    /// 否则用户点了新建、还没写字，再按一次 Alt+M 把窗口拎到前面，内容就会突然变成上次那个文件。
    /// </summary>
    private bool _restoreLastDone;

    public MarkdownWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowChrome.Apply(this, TitleBar, Root);
        AppWindow.Title = "Markdown 笔记";
        AppWindow.Closing += OnClosing;
        EditorView.Loaded += OnEditorLoaded;
        Root.ActualThemeChanged += (_, _) => _bridge?.SetTheme(IsDark);
        UpdateChrome();
    }

    public bool IsOpen => _open;

    private bool IsDark => Root.ActualTheme == ElementTheme.Dark;

    /// <summary>唤出窗口；带路径时顺便打开该文件（托盘菜单与 Alt+M 都走这里）。</summary>
    public void Present(string? path = null)
    {
        if (!_open)
        {
            _open = true;
            AppWindow.IsShownInSwitchers = true;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            AppWindow.MoveAndResize(ScreenUtil.PlaceNearCursor(hwnd, 1100, 760));
            Activate();
        }
        else
        {
            Activate();
        }

        // 唤出窗口后把焦点还给编辑器：Alt+M → 直接打字/Ctrl+F 应该立刻生效，
        // 而不是先点一下正文才有反应。
        FocusEditor();

        if (!string.IsNullOrWhiteSpace(path))
        {
            // 外部直接把文件丢进来（命令行 / 托盘指定）也不能绕过"未保存内容怎么办"。
            _ = OpenWithProtectionAsync(path);
            return;
        }

        // 没指定文件时：只有"确实是空的、没有未保存内容、且这次唤出还没恢复过"才接着上次的笔记。
        // 少了 IsDirty 这一条，用户新建一篇随手写两行，再按一次 Alt+M（或点托盘）就会被
        // 上次的文件顶掉，而这条路径不经过任何确认对话框——静默丢稿。
        if (!_restoreLastDone && _session.Path is null && !_session.IsDirty && _session.Text.Length == 0)
        {
            _restoreLastDone = true;
            var last = _host.Settings.LastMarkdownPath;
            if (!string.IsNullOrWhiteSpace(last) && File.Exists(last))
            {
                OpenPath(last);
            }
        }
    }

    public void Dismiss()
    {
        if (!_open)
        {
            return;
        }

        _open = false;
        AppWindow.Hide();
        AppWindow.IsShownInSwitchers = false;
    }

    /// <summary>换了目标文件，但先把手上没保存的内容处理掉（保存 / 放弃 / 取消）。</summary>
    private async Task OpenWithProtectionAsync(string path)
    {
        if (!await ProtectDirtyAsync())
        {
            return;
        }

        OpenPath(path);
    }

    /// <summary>退出清理专用：放行真正的关闭，避免 Shutdown 被 Closing 的取消卡住。</summary>
    public void AllowClose() => _allowClose = true;

    // ── 编辑器的启动与降级 ────────────────────────────────────────────────

    private async void OnEditorLoaded(object sender, RoutedEventArgs e)
    {
        await TryStartEditorAsync();
    }

    private async Task TryStartEditorAsync()
    {
        if (_bridge is not null)
        {
            return;
        }

        var bridge = new EditorBridge(EditorView);
        _bridge = bridge;
        bridge.Ready += OnEditorReady;
        bridge.Changed += OnEditorChanged;
        bridge.SaveRequested += () => _ = SaveAsync();
        bridge.LinkRequested += OnLinkRequested;
        bridge.Failed += OnEditorFailed;
        bridge.PageError += OnEditorPageError;
        bridge.UiStateChanged += OnEditorUiState;
        // 桥可能比"打开文档"更晚建好（窗口首次唤出时），所以目录要在这里补喂一次。
        bridge.SetDocumentFolder(_documentFolder);

        StartDraftTimer();
        PruneStaleDrafts();

        UpdateStatus("正在启动编辑器…");
        if (!await bridge.LoadAsync())
        {
            // 具体原因已经由 Failed 事件写到降级页上了，这里只更新状态条。
            UpdateStatus("编辑器不可用");
        }
    }

    /// <summary>
    /// 崩溃草稿：每 15 秒看一眼，有未保存修改就落一份。
    /// 之前只有"写盘失败"才存草稿，进程崩溃或断电时其实什么都没留下——
    /// 这条计时器就是补那个洞的。内容没变就不写，所以空闲时零开销。
    /// </summary>
    private void StartDraftTimer()
    {
        if (_draftTimer is not null)
        {
            return;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = DraftInterval;
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (_session.IsDirty && _session.Path is not null)
            {
                _ = SaveDraftAsync();
            }
        };
        _draftTimer = timer;
        timer.Start();
    }

    /// <summary>清掉过期残稿与写了一半的孤儿文件，避免数据目录里越堆越多。</summary>
    private void PruneStaleDrafts()
    {
        _ = Task.Run(() => MarkdownFileStore.PruneDrafts(DraftRetention));
    }

    /// <summary>把"当前文档在哪个目录"同步给桥（本地图片显示靠它）。</summary>
    private void SyncDocumentFolder(string? path)
    {
        var folder = string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);
        _documentFolder = folder;
        _bridge?.SetDocumentFolder(folder);
    }

    private void OnEditorReady(string text)
    {
        var content = _pendingText ?? _session.Text;
        _pendingText = null;
        _lastLoadedText = content;

        _bridge?.SetTheme(IsDark);
        _bridge?.SetMarkdown(content);

        // 主题与内容都下发之后再补一次模式状态：用户在编辑器没起来之前点过按钮，
        // 这些 Post 会被桥丢掉（未 ready），必须在 ready 后补发。
        _bridge?.Post("setOutline", OutlineToggle.IsChecked == true ? "on" : "off");
        _bridge?.Post("setFocus", FocusToggle.IsChecked == true ? "on" : "off");

        UpdateStatus(content.Length == 0 ? "就绪" : "已打开");
        UpdateChrome();
        FocusEditor();
    }

    // 用 Checked/Unchecked 而不是 Click：Click 触发时 IsChecked 还没翻转（真机实测拿到的是旧值）。
    private void OnOutlineChanged(object sender, RoutedEventArgs e)
    {
        _bridge?.Post("setOutline", OutlineToggle.IsChecked == true ? "on" : "off");
    }

    private void OnFocusChanged(object sender, RoutedEventArgs e)
    {
        _bridge?.Post("setFocus", FocusToggle.IsChecked == true ? "on" : "off");
    }

    /// <summary>页面内按 F8/F9 切换后回传的状态，把标题栏按钮拨到同一边。</summary>
    private void OnEditorUiState(string state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return;
        }

        var on = state.EndsWith(":on", StringComparison.Ordinal);
        if (state.StartsWith("outline:", StringComparison.Ordinal))
        {
            OutlineToggle.IsChecked = on;
        }
        else if (state.StartsWith("focus:", StringComparison.Ordinal))
        {
            FocusToggle.IsChecked = on;
        }
        else if (state.StartsWith("edit:", StringComparison.Ordinal))
        {
            // 阅读态只需要「打开 / 保存」两个入口：大纲与专注是编辑时的工具，
            // 这时候摆在标题栏上只是噪音。
            var editing = on;
            var vis = editing ? Visibility.Visible : Visibility.Collapsed;
            OutlineToggle.Visibility = vis;
            FocusToggle.Visibility = vis;
        }
    }

    private void OnEditorChanged(string text)
    {
        // setValue 之后页面可能回吐一次同内容：那不是用户编辑，别把刚打开的文档标成脏。
        if (!_session.IsDirty && string.Equals(text, _lastLoadedText, StringComparison.Ordinal))
        {
            return;
        }

        _session.MarkEdited(text);
        UpdateStatus("未保存");
        ScheduleMeta();
        SetDirty(true);

        // 没有绑定文件时不排自动保存：反正得先让用户选保存位置。
        // 文件被外部改过时也不排：自动覆盖会让用户完全看不到提示。
        if (_session.Path is not null && !_autoSaveSuspended)
        {
            ScheduleAutoSave();
        }
    }

    private void OnEditorFailed(string message)
    {
        Log.Error("Markdown 编辑器： " + message);
        EditorView.Visibility = Visibility.Collapsed;
        FallbackDetail.Text = message + "\n下载地址：" + RuntimeDownloadUrl;
        FallbackPanel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 页面脚本异常。编辑器已经跑起来时只提示、不换页——一个找不到图片、一次查找跳转失败，
    /// 都不该让人正在写的内容突然消失在一张降级页后面。
    /// </summary>
    private void OnEditorPageError(string message)
    {
        if (_bridge?.IsReady == true)
        {
            UpdateStatus("编辑器脚本异常，已记入日志");
            return;
        }

        // 还没 ready 就报错，说明页面根本没起来（Vditor 初始化失败），这时才走降级页。
        OnEditorFailed(message);
    }

    private void OnLinkRequested(string href)
    {
        // 只放行 http/https：笔记里的 file://、javascript: 一律不执行。
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            Log.Info("Markdown 笔记里点了不支持的链接：" + href);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _host.Toast.Show("无法打开链接");
        }
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        FallbackPanel.Visibility = Visibility.Collapsed;
        EditorView.Visibility = Visibility.Visible;
        _bridge?.Detach();
        _bridge = null;
        await TryStartEditorAsync();
    }

    private void OnCopyRuntimeLinkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _host.Clipboard.SetText(RuntimeDownloadUrl);
            _host.Toast.Show("已复制 WebView2 下载链接");
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    // ── 文件 ─────────────────────────────────────────────────────────────

    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        var path = await PickOpenPathAsync();
        if (path is null)
        {
            return;
        }

        if (!await ProtectDirtyAsync())
        {
            return;
        }

        OpenPath(path);
    }

    private async void OnNewClick(object sender, RoutedEventArgs e)
    {
        if (!await ProtectDirtyAsync())
        {
            return;
        }

        NewDocument();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        _ = SaveAsync();
    }

    // ── 快捷键（焦点不在 WebView 里时才走到这里） ────────────────────────

    private void OnNewShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnNewClick(this, new RoutedEventArgs());
    }

    private void OnOpenShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnOpenClick(this, new RoutedEventArgs());
    }

    private void OnSaveShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = SaveAsync();
    }

    private void OnSaveAsShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = SaveAsAsync();
    }

    private void OnFindShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _bridge?.Post("openFind", "find");
    }

    private void OnReplaceShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _bridge?.Post("openFind", "replace");
    }

    /// <summary>
    /// 把键盘焦点交还给 WebView。点「新建」、打开文件之后焦点往往还留在标题栏按钮上，
    /// 这时候打字、Ctrl+F 全都没反应，用户只会觉得"程序死了"；必须显式归还。
    /// </summary>
    private void FocusEditor()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                EditorView.Focus(FocusState.Programmatic);
            }
            catch (Exception ex)
            {
                Log.Info("Markdown 焦点归还失败：" + ex.Message);
            }
        });
    }

    /// <summary>回到空白文档。窗口不重建（重建要重新初始化 WebView2，很慢）。</summary>
    private void NewDocument()
    {
        _autoSave?.Stop();
        _session.Reset();
        _pendingText = string.Empty;
        _lastLoadedText = string.Empty;
        _autoSaveSuspended = false;
        _restoreLastDone = true;
        SyncDocumentFolder(null);
        _bridge?.SetMarkdown(string.Empty);
        UpdateChrome();
        UpdateStatus("新建笔记");
        FocusEditor();
    }

    /// <summary>另存为：有内容就换路径重写，没内容也让用户先挑个位置。</summary>
    private async Task SaveAsAsync()
    {
        if (_session.Path is null && _session.Text.Length == 0)
        {
            // 全空的笔记另存为一个空文件没有意义，直接引导去写。
            UpdateStatus("空文档，无需另存");
            return;
        }

        await SyncEditorTextAsync();
        await SaveToNewPathAsync();
    }

    private async void OpenPath(string path)
    {
        try
        {
            // 读盘放后台：32 MB 上限的文件解码+数行会卡住界面，不能占着 UI 线程。
            var result = await MarkdownFileStore.ReadAsync(path);
            if (!result.Ok)
            {
                _host.Toast.Show(result.Message);
                return;
            }

            if (result.TooLarge)
            {
                // 内容已经读回来了，但整篇塞给 WebView2 会让窗口卡住几十秒；
                // v1 明确拒绝并说明原因，比让人以为程序死了强。
                _host.Toast.Show(result.Message);
                return;
            }

            var text = result.Text;
            var encoding = result.Encoding;
            var restoredDraft = false;

            // 崩溃草稿：上次没正常关闭，且草稿内容与文件里的不同，问一句要不要恢复。
            var draft = MarkdownFileStore.TryRecoverDraft(path);
            if (draft is not null && !string.Equals(draft.Text, result.Text, StringComparison.Ordinal))
            {
                if (await AskRestoreDraftAsync(draft))
                {
                    text = draft.Text;
                    encoding = draft.Encoding;
                    restoredDraft = true;
                }
                else
                {
                    MarkdownFileStore.ClearDraft(path);
                }
            }

            // 基线仍用磁盘内容；恢复草稿就把草稿文本记为"未保存的修改"，关窗口时才拦得住。
            _session.Open(path, result.Text, result.Encoding, MarkdownFileStore.TryStamp(path));
            if (restoredDraft)
            {
                _session.MarkEdited(text);
            }

            _lastLoadedText = text;
            _pendingText = text;
            _autoSaveSuspended = false;
            _autoSave?.Stop();
            _host.RememberMarkdownPath(path);
            SyncDocumentFolder(path);

            if (_bridge?.IsReady == true)
            {
                _bridge.SetMarkdown(text);
                _pendingText = null;
                UpdateStatus(restoredDraft ? "已恢复草稿，记得保存" : "已打开");
            }

            UpdateChrome();
            FocusEditor();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _host.Toast.Show("打开文件失败：" + ex.Message);
        }
    }

    private async Task SaveAsync(bool silent = false, bool allowFallback = true)
    {
        // 键入是节流上报的，先把页面里的最新内容拉回来，再判断路径与冲突。
        await SyncEditorTextAsync();

        if (_session.Path is null)
        {
            if (silent)
            {
                return;
            }

            var picked = await PickSavePathAsync();
            if (picked is null)
            {
                return;   // 用户取消了保存对话框：什么都不做，内容仍在编辑器里
            }

            _session.Rebind(picked, _session.Text, _session.Encoding);
            SyncDocumentFolder(picked);
            UpdateChrome();
        }

        // 文件在别的程序里被改过：手动保存时问清楚，自动保存只暂停、不弹窗打断输入。
        if (HasExternalChange())
        {
            if (silent)
            {
                _autoSaveSuspended = true;
                UpdateStatus("文件已在外部修改，自动保存已暂停");
                return;
            }

            var choice = await AskConflictAsync();
            if (choice == ContentDialogResult.None)
            {
                return;
            }

            if (choice == ContentDialogResult.Secondary)
            {
                await SaveToNewPathAsync();
                return;
            }
        }

        await WriteAsync(silent, allowFallback);
    }

    /// <summary>写盘本体，「保存」与「另存为」共用。</summary>
    private async Task WriteAsync(bool silent, bool allowFallback)
    {
        UpdateStatus("保存中…");
        SaveButton.IsEnabled = false;
        try
        {
            var result = await _session.SaveAsync();
            if (result.Ok)
            {
                MarkdownFileStore.ClearDraft(_session.Path!);
                _lastLoadedText = _session.Text;
                _autoSaveSuspended = false;
                _host.RememberMarkdownPath(_session.Path!);
                // 写盘期间用户可能又敲了字：脏点要按会话的真实状态来，不能无条件熄掉。
                SetDirty(_session.IsDirty);
                UpdateMeta();
                UpdateStatus("已保存");
                return;
            }

            UpdateStatus("未保存");
            if (!silent)
            {
                _host.Toast.Show(result.Message);
            }

            // 写盘失败时立刻落一份草稿：用户接下来很可能直接关窗口。
            await SaveDraftAsync();

            // 只读 / 被占用 / 没权限：给一条"另存为"的出路，别让人对着错误文案干瞪眼。
            if (!silent && allowFallback && IsSaveAsRecoverable(result.Error))
            {
                var dialog = new ContentDialog
                {
                    Title = "这个文件写不进去",
                    Content = result.Message + "\n\n可以把它另存为一个新文件，内容不会丢。",
                    PrimaryButtonText = "另存为",
                    CloseButtonText = "稍后再说",
                    DefaultButton = ContentDialogButton.Primary,
                };

                if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
                {
                    await SaveToNewPathAsync();
                }
            }
        }
        finally
        {
            // 按会话的真实状态放开，而不是无条件 true：自动保存与手动保存可能同时在跑，
            // 先完成的那一个不能把按钮提前点亮。
            SaveButton.IsEnabled = !_session.IsSaving;
        }
    }

    private async Task SaveToNewPathAsync()
    {
        var picked = await PickSavePathAsync();
        if (picked is null)
        {
            return;
        }

        _session.Rebind(picked, _session.Text, _session.Encoding);
        SyncDocumentFolder(picked);
        UpdateChrome();
        await WriteAsync(silent: false, allowFallback: false);
    }

    /// <summary>
    /// 把页面里"此刻的全文"同步进会话。
    /// 页面侧对键入做了 140 ms 合并，所以任何写盘动作之前都要先拉一次；
    /// 拉不到（超时/未就绪）就用内存里的文本继续——少存最后几个字也远好过保存卡死。
    /// </summary>
    private async Task SyncEditorTextAsync()
    {
        if (_bridge?.IsReady != true)
        {
            return;
        }

        var generation = _session.Generation;
        var latest = await _bridge.RequestTextAsync();

        // 等待期间用户换了文档：这份结果已经不属于当前会话，丢掉。
        if (latest is null || generation != _session.Generation)
        {
            return;
        }

        if (!string.Equals(latest, _session.Text, StringComparison.Ordinal))
        {
            _session.MarkEdited(latest);
            UpdateMeta();
        }
    }

    private bool HasExternalChange()
    {
        var path = _session.Path;
        if (path is null)
        {
            return false;
        }

        var expected = _session.Stamp;
        var current = MarkdownFileStore.TryStamp(path);
        if (expected is null || current is null)
        {
            // 文件已消失、或此前没有基线：不在这里判冲突，交给写盘层报 NotFound。
            return false;
        }

        return current.Value != expected;
    }

    private static bool IsSaveAsRecoverable(MarkdownFileError error) =>
        error is MarkdownFileError.AccessDenied
            or MarkdownFileError.ReadOnly
            or MarkdownFileError.Occupied
            or MarkdownFileError.InvalidPath;

    /// <summary>
    /// 弹对话框的统一入口。窗口刚 Activate 的那一瞬间 Root.XamlRoot 还没建立，
    /// 这时候直接 ShowAsync 会抛 "This element does not have a XamlRoot"，等布局完成再弹。
    /// </summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        for (var i = 0; i < 40 && Root.XamlRoot is null; i++)
        {
            await Task.Delay(25);
        }

        if (Root.XamlRoot is null)
        {
            Log.Info("Markdown 对话框：XamlRoot 仍不可用，跳过本次提示。");
            return ContentDialogResult.None;
        }

        dialog.XamlRoot = Root.XamlRoot;
        return await dialog.ShowAsync();
    }

    private async Task<bool> AskRestoreDraftAsync(MarkdownDraft draft)
    {
        var dialog = new ContentDialog
        {
            Title = "发现未保存的草稿",
            Content = "这篇笔记上次没有正常关闭。草稿保存于 "
                + draft.SavedUtc.ToLocalTime().ToString("MM-dd HH:mm")
                + "，内容比文件里的更多。要恢复草稿吗？",
            PrimaryButtonText = "恢复草稿",
            CloseButtonText = "丢弃草稿",
            DefaultButton = ContentDialogButton.Primary,
        };

        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task<ContentDialogResult> AskConflictAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "文件已在外部被修改",
            Content = "这篇文件在别的程序里被改过。直接覆盖会丢掉那边的改动。",
            PrimaryButtonText = "用我的版本覆盖",
            SecondaryButtonText = "另存为新文件",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Secondary,
        };

        return await ShowDialogAsync(dialog);
    }

    private void ScheduleAutoSave()
    {
        if (_autoSave is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = AutoSaveIdle;
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _ = SaveAsync(silent: true);
            };
            _autoSave = timer;
        }

        _autoSave.Stop();
        _autoSave.Start();
    }

    private async Task SaveDraftAsync()
    {
        var path = _session.Path;
        if (path is null)
        {
            return;
        }

        try
        {
            await MarkdownFileStore.SaveDraftAsync(path, _session.Text, _session.Encoding);
        }
        catch (Exception ex)
        {
            Log.Info("保存草稿失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 换文档前的保护：有未保存内容时先尽力存掉；连路径都没有则问用户一句。
    /// 返回 false 表示用户选择留下当前内容，调用方应中止切换。
    /// </summary>
    private async Task<bool> ProtectDirtyAsync()
    {
        if (!_session.IsDirty)
        {
            return true;
        }

        if (_session.Path is not null)
        {
            await SaveAsync(silent: true);
            return !_session.IsDirty;
        }

        var dialog = new ContentDialog
        {
            Title = "还有未保存的内容",
            Content = "这篇笔记还没有保存到文件，继续打开别的文档会丢掉它。",
            PrimaryButtonText = "先保存",
            SecondaryButtonText = "放弃",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        var choice = await ShowDialogAsync(dialog);
        if (choice == ContentDialogResult.Primary)
        {
            await SaveAsync();
            return _session.Path is not null && !_session.IsDirty;
        }

        return choice == ContentDialogResult.Secondary;
    }

    private async Task<string?> PickOpenPathAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".md");
        picker.FileTypeFilter.Add(".markdown");
        picker.FileTypeFilter.Add(".txt");
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async Task<string?> PickSavePathAsync()
    {
        var picker = new FileSavePicker();
        picker.FileTypeChoices.Add("Markdown", new List<string> { ".md" });
        picker.SuggestedFileName = _session.Path is null
            ? "未命名笔记"
            : Path.GetFileNameWithoutExtension(_session.Path);
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    // ── 关闭 ─────────────────────────────────────────────────────────────

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        args.Cancel = true;
        CloseWithSave();
    }

    /// <summary>
    /// 关闭一律转为隐藏 + 落盘。窗口复用是刻意的：WebView2 启动要几十毫秒，
    /// 每次开关都重建会让"按 Alt+M 随手记一句"变得很迟钝。
    /// </summary>
    private async void CloseWithSave()
    {
        try
        {
            // 窗口要藏起来了，先把待触发的空闲保存取消，避免它在一秒后对着已重置的会话跑一遍。
            _autoSave?.Stop();

            if (_session.IsDirty)
            {
                if (_session.Path is null)
                {
                    if (!await ProtectDirtyAsync())
                    {
                        return;   // 用户选择取消关闭
                    }
                }
                else
                {
                    await SaveAsync(silent: true);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        _session.Reset();
        _lastLoadedText = string.Empty;
        _pendingText = null;
        _metaTimer?.Stop();
        // 隐藏后再唤出，仍然应该"接着上次的笔记"。
        _restoreLastDone = false;
        SyncDocumentFolder(null);
        _bridge?.SetMarkdown(string.Empty);
        UpdateChrome();
        UpdateStatus("就绪");
        Dismiss();
    }

    // ── 外观 ─────────────────────────────────────────────────────────────

    private void UpdateChrome()
    {
        var path = _session.Path;
        var name = path is null ? Untitled : Path.GetFileName(path);
        FileTitle.Text = name;
        PathText.Text = path ?? "尚未保存到文件（Ctrl+S 选择位置）";
        AppWindow.Title = name + " · Markdown 笔记";
        UpdateMeta();
        SetDirty(_session.IsDirty);
    }

    /// <summary>字数与编码。字数按"非空白字符"算：中文一个字算一个，和笔记类应用的直觉一致。</summary>
    private void UpdateMeta()
    {
        var text = _session.Text;
        var chars = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                chars++;
            }
        }

        MetaText.Text = $"{chars:N0} 字 · {EncodingLabel(_session.Encoding)}";
    }

    /// <summary>
    /// 键入路径上的字数刷新：整篇扫一遍是 O(n)，2 MB 的文档每个字都扫一次纯属浪费。
    /// 合并到 300 ms 一次，肉眼看不出差别。
    /// </summary>
    private void ScheduleMeta()
    {
        if (_metaTimer is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(300);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                UpdateMeta();
            };
            _metaTimer = timer;
        }

        _metaTimer.Stop();
        _metaTimer.Start();
    }

    private void SetDirty(bool dirty)
    {
        DirtyDot.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string EncodingLabel(MarkdownEncoding encoding) => encoding switch
    {
        MarkdownEncoding.Utf8Bom => "UTF-8 BOM",
        MarkdownEncoding.Gb18030 => "GB18030",
        MarkdownEncoding.Utf8 => "UTF-8",
        _ => "编码未知",
    };

    private void UpdateStatus(string text) => StatusText.Text = text;
}
