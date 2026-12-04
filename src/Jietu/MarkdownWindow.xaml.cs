using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Jietu;

/// <summary>
/// Markdown 笔记窗口：单文档 + 最近文件列表，所见即所得编辑由 WebView2 里的 Vditor 负责。
/// 文件读写、另存、最近记录与拖放拆分在 <c>MarkdownWindow.FileOps.cs</c>。
/// </summary>
public sealed partial class MarkdownWindow : Window
{
    private const string Untitled = "未命名";
    private const string RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private static readonly TimeSpan AutoSaveIdle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DraftInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DraftRetention = TimeSpan.FromDays(30);

    /// <summary>窗口隐藏且无未保存更改后，延后挂起 WebView2 进程以释放后台内存。</summary>
    private static readonly TimeSpan IdleSuspendDelay = TimeSpan.FromMinutes(5);

    private readonly AppHost _host;
    private readonly MarkdownSession _session = new();
    private EditorBridge? _bridge;
    private DispatcherQueueTimer? _autoSave;
    private DispatcherQueueTimer? _draftTimer;
    private DispatcherQueueTimer? _metaTimer;
    private DispatcherQueueTimer? _suspendTimer;
    private DispatcherQueueTimer? _boundsTimer;
    private bool _open;
    private bool _allowClose;
    private bool _applyingBounds;
    private string _lastLoadedText = string.Empty;
    private string? _suggestedFileName;

    /// <summary>当前文档所在目录：笔记里的相对路径图片靠它落到磁盘（见 <see cref="EditorBridge.SetDocumentFolder"/>）。</summary>
    private string? _documentFolder;

    /// <summary>页面还没就绪时先把内容存在这里，等 ready 后一次性下发。</summary>
    private string? _pendingText;
    private bool _autoSaveSuspended;
    private bool _restoreLastDone;
    private bool _isReadOnlyDocument;
    private bool _checkingExternal;
    private bool _dialogOpen;
    private bool _closing;
    private bool _syncingHostUiState;

    public MarkdownWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowChrome.Apply(this, TitleBar, Root);
        AppWindow.Title = "Markdown 笔记";
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Activated += OnWindowActivated;
        EditorView.Loaded += OnEditorLoaded;
        Root.ActualThemeChanged += (_, _) => _bridge?.SetTheme(IsDark);
        UpdateChrome();
    }

    public bool IsOpen => _open;

    private bool IsDark => Root.ActualTheme == ElementTheme.Dark;

    /// <summary>唤出窗口；带路径时顺便打开该文件（托盘菜单与 Alt+M 都走这里）。</summary>
    public void Present(string? path = null)
    {
        _suspendTimer?.Stop();
        _bridge?.ResumeIfSuspended();

        if (!_open)
        {
            _open = true;
            AppWindow.IsShownInSwitchers = true;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _applyingBounds = true;
            try
            {
                if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized)
                {
                    p.Restore();
                }

                AppWindow.MoveAndResize(ScreenUtil.CenterOnCursorMonitor(
                    hwnd,
                    _host.Settings.MarkdownWindowWidth,
                    _host.Settings.MarkdownWindowHeight));

                if (_host.Settings.MarkdownWindowMaximized && AppWindow.Presenter is OverlappedPresenter maxPresenter)
                {
                    maxPresenter.Maximize();
                }
            }
            finally
            {
                _applyingBounds = false;
            }

            Activate();
        }
        else
        {
            Activate();
        }

        FocusEditor();

        if (!string.IsNullOrWhiteSpace(path))
        {
            _ = OpenWithProtectionAsync(path);
            return;
        }

        if (!_restoreLastDone && _session.Path is null && !_session.IsDirty && _session.Text.Length == 0)
        {
            _restoreLastDone = true;
            var last = _host.Settings.LastMarkdownPath;
            if (!string.IsNullOrWhiteSpace(last) && File.Exists(last))
            {
                _ = OpenPathAsync(last);
            }
        }
    }

    public void Dismiss()
    {
        if (!_open)
        {
            return;
        }

        SaveWindowBoundsNow();
        _open = false;
        AppWindow.Hide();
        AppWindow.IsShownInSwitchers = false;
        ScheduleIdleSuspend();
    }

    /// <summary>退出清理专用：先落盘草稿并保存窗口尺寸，再放行关闭避免 Shutdown 被取消卡住。</summary>
    public void AllowClose()
    {
        SaveWindowBoundsNow();
        _autoSave?.Stop();
        _draftTimer?.Stop();
        if (_session.IsDirty && _session.Path is { } path)
        {
            try
            {
                MarkdownFileStore.SaveDraftAsync(path, _session.Text, _session.Encoding).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Info("退出前保存 Markdown 草稿失败：" + ex.Message);
            }
        }

        _allowClose = true;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_applyingBounds || !_open || (!args.DidSizeChange && !args.DidPresenterChange))
        {
            return;
        }

        if (_boundsTimer is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(400);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                SaveWindowBoundsNow();
            };
            _boundsTimer = timer;
        }

        _boundsTimer.Stop();
        _boundsTimer.Start();
    }

    private void SaveWindowBoundsNow()
    {
        if (!_open)
        {
            return;
        }

        _boundsTimer?.Stop();
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (presenter?.State == OverlappedPresenterState.Minimized)
        {
            return;
        }

        var maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            _host.SaveMarkdownWindowBounds(null, null, maximized: true);
            return;
        }

        var size = AppWindow.Size;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var (dipWidth, dipHeight) = ScreenUtil.ToDipSize(hwnd, size.Width, size.Height);
        _host.SaveMarkdownWindowBounds(dipWidth, dipHeight, maximized: false);
    }

    // ── 编辑器的启动、休眠与降级 ─────────────────────────────────────────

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
        bridge.ImagePasteRequested += OnImagePasteRequested;
        bridge.ReloadExternalRequested += () => _ = ReloadCurrentFileAsync(preserveScroll: true);
        bridge.SetDocumentFolder(_documentFolder);

        StartDraftTimer();
        PruneStaleDrafts();

        UpdateStatus("正在启动编辑器…");
        if (!await bridge.LoadAsync())
        {
            UpdateStatus("编辑器不可用");
        }
    }

    private void ScheduleIdleSuspend()
    {
        if (_bridge?.IsReady != true || _session.IsDirty)
        {
            return;
        }

        if (_suspendTimer is null)
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = IdleSuspendDelay;
            timer.IsRepeating = false;
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                if (!_open && !_session.IsDirty && _bridge is { IsReady: true } bridge)
                {
                    await bridge.TrySuspendAsync();
                }
            };
            _suspendTimer = timer;
        }

        _suspendTimer.Stop();
        _suspendTimer.Start();
    }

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

    private void PruneStaleDrafts()
    {
        _ = Task.Run(() => MarkdownFileStore.PruneDrafts(DraftRetention));
    }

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
        _bridge?.SetReaderPrefs(_host.Settings.MarkdownFontSize, _host.Settings.MarkdownMeasure);
        _bridge?.SetMarkdown(content, readOnly: _isReadOnlyDocument);

        FindButton.Visibility = Visibility.Visible;
        PrefsButton.Visibility = Visibility.Visible;
        OutlineToggle.Visibility = Visibility.Visible;
        SyncModeToggleVisibility();
        _bridge?.Post("setOutline", OutlineToggle.IsChecked == true ? "on" : "off");
        _bridge?.Post("setFocus", FocusToggle.IsChecked == true ? "on" : "off");

        UpdateStatus(_isReadOnlyDocument ? "只读预览" : (content.Length == 0 ? "就绪" : (_session.IsDirty ? "未保存" : "已打开")));
        UpdateChrome();
        FocusEditor();
    }

    private void OnImagePasteRequested(string name, byte[] bytes)
    {
        try
        {
            var targetFolder = _documentFolder ?? EditorBridge.DraftImageHostFolder;
            var relPath = MarkdownFileStore.SavePastedImage(targetFolder, name, bytes);
            if (relPath is null)
            {
                _host.Toast.Show("图片保存失败（格式不支持或超过 20 MB）");
                return;
            }

            _bridge?.InsertMarkdown($"![]({relPath})\n");
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _host.Toast.Show("插入图片失败：" + ex.Message);
        }
    }

    private bool _syncingModeToggle;

    private void SyncModeToggleVisibility()
    {
        if (_bridge?.IsReady != true)
        {
            return;
        }

        ModeToggle.Visibility = _isReadOnlyDocument ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Visibility = _isReadOnlyDocument ? Visibility.Collapsed : Visibility.Visible;
        if (_isReadOnlyDocument)
        {
            FocusToggle.Visibility = Visibility.Collapsed;
        }
    }

    private void OnFindClick(object sender, RoutedEventArgs e)
    {
        _bridge?.Post("openFind", "find");
        FocusEditor();
    }

    private void OnPrefsFlyoutOpening(object sender, object e)
    {
        var fontSize = _host.Settings.MarkdownFontSize;
        var measure = _host.Settings.MarkdownMeasure;
        FontSmallItem.Text = (fontSize == 14 ? "✓ " : "   ") + "字号：紧凑 (14px)";
        FontDefaultItem.Text = (fontSize == 16 ? "✓ " : "   ") + "字号：标准 (16px)";
        FontLargeItem.Text = (fontSize == 18 ? "✓ " : "   ") + "字号：舒适 (18px)";
        FontXLargeItem.Text = (fontSize == 20 ? "✓ " : "   ") + "字号：大字 (20px)";
        MeasureStandardItem.Text = (measure != "wide" ? "✓ " : "   ") + "版宽：标准阅读 (820px)";
        MeasureWideItem.Text = (measure == "wide" ? "✓ " : "   ") + "版宽：宽屏视野 (1080px)";
    }

    private void OnFontSizePickClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag } && int.TryParse(tag, out var size))
        {
            _host.SaveMarkdownReaderPrefs(size, _host.Settings.MarkdownMeasure);
            _bridge?.SetReaderPrefs(_host.Settings.MarkdownFontSize, _host.Settings.MarkdownMeasure);
        }
    }

    private void OnMeasurePickClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string measure })
        {
            _host.SaveMarkdownReaderPrefs(_host.Settings.MarkdownFontSize, measure);
            _bridge?.SetReaderPrefs(_host.Settings.MarkdownFontSize, _host.Settings.MarkdownMeasure);
        }
    }

    private void OnModeToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingModeToggle)
        {
            return;
        }

        if (_isReadOnlyDocument)
        {
            _syncingModeToggle = true;
            ModeToggle.IsChecked = false;
            _syncingModeToggle = false;
            return;
        }

        var editing = ModeToggle.IsChecked == true;
        ModeLabel.Text = editing ? "编辑中" : "编辑";
        FocusToggle.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        _bridge?.Post("setEditing", editing ? "on" : "off");
        FocusEditor();
    }

    private void OnOutlineChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingHostUiState)
        {
            return;
        }

        _bridge?.Post("setOutline", OutlineToggle.IsChecked == true ? "on" : "off");
    }

    private void OnFocusChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingHostUiState)
        {
            return;
        }

        _bridge?.Post("setFocus", FocusToggle.IsChecked == true ? "on" : "off");
    }

    private void OnEditorUiState(string state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return;
        }

        var on = state.EndsWith(":on", StringComparison.Ordinal);
        if (state.StartsWith("outline:", StringComparison.Ordinal))
        {
            _syncingHostUiState = true;
            try { OutlineToggle.IsChecked = on; }
            finally { _syncingHostUiState = false; }
        }
        else if (state.StartsWith("focus:", StringComparison.Ordinal))
        {
            _syncingHostUiState = true;
            try { FocusToggle.IsChecked = on; }
            finally { _syncingHostUiState = false; }
        }
        else if (state.StartsWith("edit:", StringComparison.Ordinal))
        {
            var editing = on;
            _syncingModeToggle = true;
            ModeToggle.IsChecked = editing;
            ModeLabel.Text = editing ? "编辑中" : "编辑";
            _syncingModeToggle = false;
            FocusToggle.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (state.StartsWith("fontSize:", StringComparison.Ordinal)
                 && int.TryParse(state.AsSpan("fontSize:".Length), out var fontSize))
        {
            _host.SaveMarkdownReaderPrefs(fontSize, _host.Settings.MarkdownMeasure);
        }
    }

    private void OnEditorChanged(string text)
    {
        if (!_session.IsDirty && string.Equals(text, _lastLoadedText, StringComparison.Ordinal))
        {
            return;
        }

        _session.MarkEdited(text);
        UpdateStatus("未保存");
        ScheduleMeta();
        SetDirty(true);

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

    private void OnEditorPageError(string message)
    {
        if (_bridge?.IsReady == true)
        {
            UpdateStatus("编辑器脚本异常，已记入日志");
            return;
        }

        OnEditorFailed(message);
    }

    private void OnLinkRequested(string href)
    {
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

    // ── 工具栏与快捷键 ───────────────────────────────────────────────────

    private async void OnOpenClick(object sender, RoutedEventArgs e)
    {
        var path = await PickOpenPathAsync();
        if (path is null)
        {
            return;
        }

        await OpenWithProtectionAsync(path);
    }

    private async void OnNewClick(object sender, RoutedEventArgs e)
    {
        if (!await ProtectDirtyAsync())
        {
            return;
        }

        NewDocument();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => _ = SaveAsync();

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
        FocusEditor();
    }

    private void OnReplaceShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _bridge?.Post("openFind", "replace");
        FocusEditor();
    }

    private void OnEditShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_isReadOnlyDocument)
        {
            return;
        }

        var next = ModeToggle.IsChecked != true;
        ModeToggle.IsChecked = next;
    }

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

    private void NewDocument()
    {
        _autoSave?.Stop();
        _session.Reset();
        _isReadOnlyDocument = false;
        _suggestedFileName = null;
        _pendingText = string.Empty;
        _lastLoadedText = string.Empty;
        _autoSaveSuspended = false;
        _restoreLastDone = true;
        SyncDocumentFolder(null);
        SyncModeToggleVisibility();
        _bridge?.SetMarkdown(string.Empty);
        UpdateChrome();
        UpdateStatus("新建笔记");
        FocusEditor();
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

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        args.Cancel = true;
        _ = CloseWithSaveAsync();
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

        var minutes = chars > 0 ? Math.Max(1, (int)Math.Ceiling(chars / 350.0)) : 0;
        var readTime = minutes > 0 ? $" · 约 {minutes} 分钟" : string.Empty;
        MetaText.Text = $"{chars:N0} 字{readTime} · {EncodingLabel(_session.Encoding)}";
    }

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
