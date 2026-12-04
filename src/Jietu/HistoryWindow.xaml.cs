using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace Jietu;

public sealed partial class HistoryWindow : Window
{
    private enum HistoryFilter
    {
        All,
        Text,
        Image,
        Shot,
        Pinned
    }

    private const int PageSize = 48;
    private readonly AppHost _host;
    private readonly ObservableCollection<ClipRow> _rows = [];
    private readonly DispatcherTimer _searchTimer;
    private HistoryFilter _filter = HistoryFilter.All;
    private HistoryCursor? _cursor;
    private ScrollViewer? _scroll;
    private bool _open;
    private bool _allowClose;
    private bool _hiding;
    private bool _hasMore = true;
    private bool _loadingPage;
    private bool _followUp;
    private bool _awaitingLayout;
    private int _fillLoads;
    private int _epoch;
    private readonly HashSet<string> _loadedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private ClipRow? _watched;
    private CancellationTokenSource? _searchCts;
    private bool _previewExplicitlyOpened;
    private bool _previewOpen;
    private int _previewToken;
    private int _entranceBudget;
    private double _thumbX;
    private const string RowActionsTag = "row-actions";
    public bool IsOpen => _open;

    public PasteTarget PasteTarget { get; private set; }

    private string FilterKey => _filter switch
    {
        HistoryFilter.Text => "text", 
        HistoryFilter.Image => "image", 
        HistoryFilter.Shot => "shot", 
        HistoryFilter.Pinned => "pinned", 
        _ => "all", 
    };

    public HistoryWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowChrome.Apply(this, TitleBar, Root);
        Root.ActualThemeChanged += (_, _) => UpdateFilterChips();
        GlassOverlays.Glassify(PausedBar);
        ItemList.ItemsSource = _rows;
        ItemList.Loaded += (object _, RoutedEventArgs _) =>
        {
            EnsureScroll();
        };
        Root.PreviewKeyDown += OnPreviewKey;
        _searchTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160L)
        };
        _searchTimer.Tick += (object? _, object _) =>
        {
            _searchTimer.Stop();
            if (_open)
            {
                Reload();
            }
        };
        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
        {
            overlappedPresenter.IsAlwaysOnTop = true;
            overlappedPresenter.PreferredMinimumWidth = 360;
            overlappedPresenter.PreferredMinimumHeight = 480;
        }
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch
        {
        }
        AppWindow.Closing += (AppWindow _, AppWindowClosingEventArgs e) =>
        {
            if (!_allowClose && !_hiding)
            {
                e.Cancel = true;
                Dismiss();
            }
        };
    }

    public void AllowClose()
    {
        _allowClose = true;
    }

    public void Present(PasteTarget pasteTarget)
    {
        PasteTarget = pasteTarget;
        _open = true;
        _previewExplicitlyOpened = false;
        _previewOpen = false;
        _previewToken++;
        PreviewHost.Visibility = Visibility.Collapsed;
        ClearConfirmFlyout?.Hide();
        SetPaused(_host.IsPaused);
        UpdateFilterChips();
        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
        {
            overlappedPresenter.IsAlwaysOnTop = true;
        }
        nint hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.MoveAndResize(ScreenUtil.PlaceNearCursor(hwnd, 420, 680));

        try
        {
            AppWindow.IsShownInSwitchers = true;
        }
        catch
        {
        }
        Activate();
        NativeMethods.BringToForeground(hwnd);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_open)
            {
                NativeMethods.BringToForeground(hwnd);
            }
        });
        _searchTimer.Stop();
        // 打开窗口默认不选中任何一条：选中意味着“即将粘贴这一条”，
        // 强选第一项会让用户以为已经命中，也把行内动作按钮常显出来。
        ItemList.SelectedIndex = -1;
        Reload();
        SearchBox.Focus(FocusState.Programmatic);
        UpdateSearchClear();
        // 本次打开的第一批行做错峰入场
        _entranceBudget = 14;
        Motion.WindowIn(Root);
    }

    public void Dismiss()
    {
        _open = false;
        _searchTimer.Stop();
        CancelPendingSearch();
        ClearConfirmFlyout?.Hide();
        _hiding = true;
        AppWindow.Hide();
        _hiding = false;
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch
        {
        }
        if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
        {
            overlappedPresenter.IsAlwaysOnTop = false;
        }
        NativeMethods.SetWindowPos(WindowNative.GetWindowHandle(this), NativeMethods.HwndNotopmost, 0, 0, 0, 0, 19u);
    }

    public void SetPaused(bool paused)
    {
        PausedBar.IsOpen = paused;
    }

    public void NotifyInserted(ClipRecord record)
    {
        if (!_open)
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            Reload();
            return;
        }
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Id == record.Id)
            {
                _rows.RemoveAt(i);
                _loadedIds.Remove(record.Id);
                break;
            }
        }
        if (!Accepts(record))
        {
            UpdateEmpty();
            return;
        }
        InsertRow(ClipRow.From(record));
        UpdateEmpty();
    }

    public void NotifyPurged()
    {
        if (_open)
        {
            Reload();
        }
    }

    public void NotifyRecognized(string id, string text)
    {
        if (!_open)
        {
            return;
        }
        ClipRow? matched = _rows.FirstOrDefault((ClipRow r) => r.Id == id);
        if (matched != null)
        {
            matched.UpdateRecognizedText(text);
            if (_previewExplicitlyOpened && ItemList.SelectedItem == matched)
            {
                ShowPreview(matched);
            }
        }
    }

    internal void Reload()
    {
        _epoch++;
        CancelPendingSearch();
        _rows.Clear();
        _loadedIds.Clear();
        _hidden.Clear();
        _cursor = null;
        _hasMore = true;
        _followUp = false;
        _fillLoads = 0;
        if (!_loadingPage)
        {
            LoadPage();
        }
    }

    private void CancelPendingSearch()
    {
        var previous = Interlocked.Exchange(ref _searchCts, null);
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private async void LoadPage()
    {
        if (_loadingPage || !_hasMore || !_open)
        {
            return;
        }
        _loadingPage = true;
        CancelPendingSearch();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;
        int epoch = _epoch;
        string search = SearchBox.Text;
        string filter = FilterKey;
        HistoryCursor? cursor = _cursor;
        IReadOnlyList<ClipRecord>? records = null;
        try
        {
            records = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _host.Search(search, filter, 48, cursor);
            }, token);
        }
        catch (OperationCanceledException)
        {
            // 查询已被新请求或关窗取消，无需记录日志
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
        try
        {
            if (token.IsCancellationRequested || epoch != _epoch || !_open)
            {
                _loadingPage = false;
                if (_open && epoch != _epoch)
                {
                    LoadPage();
                }
                return;
            }
            if (records == null)
            {
                _loadingPage = false;
                return;
            }
            if (records.Count < 48)
            {
                _hasMore = false;
            }
            foreach (ClipRecord item in records)
            {
                _cursor = new HistoryCursor(item.Pinned ? 1 : 0, item.CreatedUtc, item.Id);
                if (!_hidden.Contains(item.Id) && _loadedIds.Add(item.Id))
                {
                    _rows.Add(ClipRow.From(item));
                }
            }
            _loadingPage = false;
            StampShortcuts();
            UpdateEmpty();
            EnsureScroll();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ContinueIfNeeded);
        }
        catch (Exception ex)
        {
            _loadingPage = false;
            Log.Error(ex);
        }
    }

    private void ContinueIfNeeded()
    {
        if (!_open || !_hasMore || _loadingPage || _scroll == null)
        {
            return;
        }
        if (_scroll.ViewportHeight <= 1.0)
        {
            if (!_awaitingLayout)
            {
                _awaitingLayout = true;
                SizeChangedEventHandler handler = null!;
                handler = (object _, SizeChangedEventArgs _) =>
                {
                    // 触发一次就退订：不退订的话窗口生命周期内每次 resize
                    // 都会多调一次 ContinueIfNeeded，越挂越多。
                    _scroll!.SizeChanged -= handler;
                    _awaitingLayout = false;
                    ContinueIfNeeded();
                };
                _scroll.SizeChanged += handler;
            }
        }
        else if (_scroll.ScrollableHeight <= 8.0)
        {
            if (_fillLoads < 3)
            {
                _fillLoads++;
                LoadPage();
            }
        }
        else if (_followUp && _scroll.ScrollableHeight - _scroll.VerticalOffset < 240.0)
        {
            _followUp = false;
            LoadPage();
        }
    }

    private void EnsureScroll()
    {
        if (_scroll == null)
        {
            _scroll = FindScroll(ItemList);
            if (_scroll != null)
            {
                _scroll.ViewChanged += OnViewChanged;
            }
        }
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate && _scroll != null && _open && _hasMore && !_loadingPage && _scroll.ScrollableHeight > 8.0 && _scroll.ScrollableHeight - _scroll.VerticalOffset < 240.0)
        {
            _followUp = true;
            LoadPage();
        }
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if (root is ScrollViewer result)
        {
            return result;
        }
        int childrenCount = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < childrenCount; i++)
        {
            ScrollViewer? scrollViewer = FindScroll(VisualTreeHelper.GetChild(root, i));
            if (scrollViewer != null)
            {
                return scrollViewer;
            }
        }
        return null;
    }

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<HistoryFilter>(tag, out var result) && _filter != result)
        {
            _filter = result;
            UpdateFilterChips();
            Reload();
        }
    }

    private void UpdateFilterChips()
    {
        SetChipActive(FilterAllButton, _filter == HistoryFilter.All);
        SetChipActive(FilterTextButton, _filter == HistoryFilter.Text);
        SetChipActive(FilterImageButton, _filter == HistoryFilter.Image);
        SetChipActive(FilterShotButton, _filter == HistoryFilter.Shot);
        SetChipActive(FilterPinnedButton, _filter == HistoryFilter.Pinned);
        LayoutSegmentThumb(animate: true);
    }

    /// <summary>把分段控件的滑块滑到当前筛选位置（首帧直接落位，避免入场时飞入）。</summary>
    private void LayoutSegmentThumb(bool animate)
    {
        double width = FilterStrip.ActualWidth - 6.0;
        if (width <= 8.0)
        {
            return;
        }
        double segment = width / 5.0;
        SegThumb.Width = segment;
        double target = segment * (int)_filter;
        if (!animate)
        {
            _thumbX = target;
            SegThumbTr.TranslateX = target;
            return;
        }
        double from = _thumbX;
        _thumbX = target;
        Motion.MoveX(SegThumb, SegThumbTr, from, target, 340, Motion.Spring(0.18));
    }

    private void OnFilterStripSizeChanged(object sender, SizeChangedEventArgs e)
    {
        LayoutSegmentThumb(animate: false);
    }

    private static void SetChipActive(Button button, bool active)
    {
        button.Foreground = (Brush)Application.Current.Resources[active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"];
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void InsertRow(ClipRow row)
    {
        _hidden.Remove(row.Id);
        if (!_rows.Any((ClipRow existing) => existing.Id == row.Id))
        {
            _loadedIds.Add(row.Id);
            _rows.Insert(IndexFor(row), row);
            StampShortcuts();
        }
    }

    private int IndexFor(ClipRow row)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (Compare(row, _rows[i]) < 0)
            {
                return i;
            }
        }
        return _rows.Count;
    }

    private static int Compare(ClipRow left, ClipRow right)
    {
        if (left.Pinned != right.Pinned)
        {
            if (!left.Pinned)
            {
                return 1;
            }
            return -1;
        }
        return right.CreatedUtc.CompareTo(left.CreatedUtc);
    }

    private bool Accepts(ClipRecord record)
    {
        switch (_filter)
        {
        case HistoryFilter.Text:
        {
            bool result;
            switch (record.Kind)
            {
            case "text":
            case "rich":
            case "file":
                result = true;
                break;
            default:
                result = false;
                break;
            }
            return result;
        }
        case HistoryFilter.Image:
            return record.Kind == "image" && record.Source != "screenshot";
        case HistoryFilter.Shot:
            return record.Source == "screenshot";
        case HistoryFilter.Pinned:
            return record.Pinned;
        default:
            return true;
        }
    }

    private void UpdateEmpty()
    {
        UpdateHeaderMeta();
        if (_rows.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            ItemList.Visibility = Visibility.Visible;
            return;
        }
        bool hasSearch = !string.IsNullOrWhiteSpace(SearchBox.Text);
        bool appeared = EmptyState.Visibility != Visibility.Visible;
        EmptyState.Visibility = Visibility.Visible;
        ItemList.Visibility = Visibility.Collapsed;
        EmptyIcon.Glyph = (hasSearch ? "\ue721" : "\ue77f");
        TextBlock emptyText = EmptyText;
        string emptyMessage;
        if (hasSearch)
        {
            emptyMessage = "没有匹配的内容";
        }
        else
        {
            emptyMessage = ((_filter == HistoryFilter.All) ? "还没有复制记录" : "没有这类记录");
        }
        emptyText.Text = emptyMessage;
        if (appeared)
        {
            var transform = Motion.Prep(EmptyState);
            Motion.Fade(EmptyState, 0, 1, 220, Motion.Ease);
            Motion.Scale(EmptyState, transform, 0.96, 1, 340, Motion.Spring(0.2));
        }
    }

    /// <summary>标题栏副标题：仅有筛选/搜索时给出结果数，避免误导的总量。</summary>
    private void UpdateHeaderMeta()
    {
        bool filtered = !string.IsNullOrWhiteSpace(SearchBox.Text) || _filter != HistoryFilter.All;
        if (_rows.Count == 0)
        {
            HeaderMeta.Text = _host.IsPaused ? "记录已暂停" : "";
            return;
        }
        HeaderMeta.Text = filtered ? $"{_rows.Count} 条结果" : $"{_rows.Count} 项";
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        UpdateSearchClear();
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void UpdateSearchClear()
    {
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnSearchFocus(object sender, RoutedEventArgs e)
    {
        Motion.Fade(SearchFocusRing, 0, 1, 170, Motion.Ease);
    }

    private void OnSearchFocusOut(object sender, RoutedEventArgs e)
    {
        Motion.Fade(SearchFocusRing, 1, 0, 190, Motion.EaseIn);
    }

    private void StampShortcuts()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].SetShortcut((i < 9) ? (i + 1).ToString() : "");
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (object item in e.RemovedItems)
        {
            UpdateRowActions(item as ClipRow, show: false);
        }
        foreach (object item in e.AddedItems)
        {
            UpdateRowActions(item as ClipRow, show: true);
        }
        Watch(ItemList.SelectedItem as ClipRow);
    }

    private void UpdateRowActions(ClipRow? row, bool show)
    {
        if (row != null && ItemList.ContainerFromItem(row) is FrameworkElement container)
        {
            SetRowActions(container, show);
        }
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement surface)
        {
            SetRowActions(surface, show: true);
        }
    }

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement surface)
        {
            // 键盘选中的行始终保持动作按钮可见，不被指针离开抹掉
            if (surface.DataContext is ClipRow row && ReferenceEquals(ItemList.SelectedItem, row))
            {
                return;
            }
            SetRowActions(surface, show: false);
        }
    }

    /// <summary>行内动作按钮的淡入淡出（Apple 式“悬停才浮现”）。</summary>
    private static void SetRowActions(FrameworkElement surface, bool show)
    {
        FrameworkElement? panel = FindByTag(surface, RowActionsTag);
        if (panel == null)
        {
            return;
        }
        if (show)
        {
            Motion.Fade(panel, 0, 1, 170, Motion.Ease);
        }
        else
        {
            Motion.Fade(panel, 1, 0, 140, Motion.EaseIn);
        }
    }

    private static FrameworkElement? FindByTag(DependencyObject root, string tag)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Tag as string == tag)
            {
                return element;
            }
            FrameworkElement? nested = FindByTag(child, tag);
            if (nested != null)
            {
                return nested;
            }
        }
        return null;
    }

    /// <summary>预览卡片：自下而上弹出。</summary>
    private void ShowPreviewHost()
    {
        if (_previewOpen)
        {
            return;
        }
        _previewOpen = true;
        _previewToken++;
        PreviewHost.Visibility = Visibility.Visible;
        Motion.Fade(PreviewHost, 0, 1, 210, Motion.Ease);
        Motion.MoveY(PreviewHost, PreviewTr, 14, 0, 340, Motion.Spring(0.16));
        Motion.Scale(PreviewHost, PreviewTr, 0.98, 1, 340, Motion.Ease);
    }

    /// <summary>预览卡片：轻缩放 + 下沉淡出。</summary>
    private void HidePreview()
    {
        if (!_previewOpen)
        {
            PreviewHost.Visibility = Visibility.Collapsed;
            return;
        }
        _previewOpen = false;
        int token = ++_previewToken;
        Motion.MoveY(PreviewHost, PreviewTr, 0, 10, 180, Motion.EaseIn);
        Motion.Scale(PreviewHost, PreviewTr, 1, 0.985, 180, Motion.EaseIn);
        Motion.Fade(PreviewHost, 1, 0, 160, Motion.EaseIn, 0, () =>
        {
            if (token == _previewToken)
            {
                PreviewHost.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void Watch(ClipRow? row)
    {
        if (_watched != null)
        {
            _watched.PropertyChanged -= OnWatchedChanged;
        }
        _watched = row;
        if (row != null)
        {
            row.PropertyChanged += OnWatchedChanged;
            if (row.IsImage)
            {
                // 触发即忘：缩略图加载内部已捕获异常，选中回调不等它
                _ = row.EnsureThumbnailAsync();
            }
        }
        if (_previewExplicitlyOpened)
        {
            ShowPreview(row);
        }
        else
        {
            HidePreview();
        }
    }

    private void OnWatchedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if ((e.PropertyName == "Preview" || e.PropertyName == "RecognizedText") && sender == _watched && _previewExplicitlyOpened)
        {
            ShowPreview(_watched);
        }
    }

    private int _previewRequestSeq;

    private async void ShowPreview(ClipRow? row)
    {
        var seq = ++_previewRequestSeq;
        if (row == null)
        {
            HidePreview();
            return;
        }

        string? content;
        if (row.IsImage && row.RecognizedText != null)
        {
            content = row.RecognizedText;
        }
        else
        {
            var id = row.Id;
            content = await Task.Run(() => _host.ReadText(id));
            if (seq != _previewRequestSeq || !_open)
            {
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(content) && !row.IsImage)
        {
            content = row.Preview;
        }
        content = content?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(content))
        {
            HidePreview();
            return;
        }
        if (row.IsImage)
        {
            PreviewTypeIcon.Glyph = "\ue8c1";
            PreviewCaption.Text = (string.IsNullOrEmpty(row.TimeText) ? "识别文字 (OCR)" : ("识别文字 (OCR) · " + row.TimeText));
        }
        else
        {
            PreviewTypeIcon.Glyph = "\ue8a5";
            PreviewCaption.Text = (string.IsNullOrEmpty(row.TimeText) ? "全文预览" : ("全文预览 · " + row.TimeText));
        }
        PreviewText.Text = content;
        var lineCount = CountLines(content);
        PreviewStats.Text = $"{lineCount} 行 · {content.Length:N0} 字符";
        ResetCopyButton();
        ShowPreviewHost();
        ConstrainPreview(PreviewHost.ActualWidth);
        ClipRow target = row;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_open && ItemList.SelectedItem == target)
            {
                ItemList.ScrollIntoView(target);
            }
        });
    }

    private void ToggleRowPreview(ClipRow row)
    {
        if (_previewExplicitlyOpened && ItemList.SelectedItem == row)
        {
            _previewExplicitlyOpened = false;
            HidePreview();
        }
        else
        {
            ItemList.SelectedItem = row;
            _previewExplicitlyOpened = true;
            ShowPreview(row);
        }
    }

    private void OnTogglePreviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipRow dataContext })
        {
            ToggleRowPreview(dataContext);
        }
    }

    private void OnClosePreviewClick(object sender, RoutedEventArgs e)
    {
        _previewExplicitlyOpened = false;
        HidePreview();
    }

    private static int CountLines(string text)
    {
        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }

    private int _copyPreviewToken;

    private async void OnCopyPreviewClick(object sender, RoutedEventArgs e)
    {
        string content = PreviewText.Text;
        if (!string.IsNullOrEmpty(content))
        {
            var token = ++_copyPreviewToken;
            try
            {
                _host.CopyText(content);
            }
            catch (Exception ex)
            {
                Log.Error(ex);
                CopyPreviewText.Text = "复制失败";
                await Task.Delay(1500);
                if (token == _copyPreviewToken)
                {
                    ResetCopyButton();
                }

                return;
            }
            CopyPreviewIcon.Glyph = "\ue73e";
            CopyPreviewText.Text = "已复制";
            await Task.Delay(1500);
            if (token == _copyPreviewToken)
            {
                ResetCopyButton();
            }
        }
    }

    private void ResetCopyButton()
    {
        _copyPreviewToken++;
        CopyPreviewIcon.Glyph = "\ue8c8";
        CopyPreviewText.Text = "复制";
    }

    private void OnPreviewHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ConstrainPreview(e.NewSize.Width);
    }

    private void ConstrainPreview(double hostWidth)
    {
        double maxWidth = hostWidth - 28.0;
        if (maxWidth > 40.0)
        {
            PreviewText.MaxWidth = maxWidth;
        }
    }

    private void OnCancelClear(object sender, RoutedEventArgs e)
    {
        ClearConfirmFlyout?.Hide();
    }

    private void OnConfirmClear(object sender, RoutedEventArgs e)
    {
        ClearConfirmFlyout?.Hide();
        _host.ClearHistory();
        ClipRow.ClearThumbnails();
        Reload();
    }

    private void OnPinToDeskClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipRow row })
        {
            if (row.IsImage)
            {
                if (!string.IsNullOrEmpty(row.ImagePath) && File.Exists(row.ImagePath))
                {
                    _host.PinFile(row.ImagePath);
                    Dismiss();
                }
                else
                {
                    _host.Toast.Show("图片文件已不存在");
                }
            }
            else
            {
                string? noteText = _host.ReadText(row.Id);
                if (string.IsNullOrWhiteSpace(noteText)) noteText = row.Preview;
                if (!string.IsNullOrWhiteSpace(noteText))
                {
                    _host.PinText(noteText);
                    Dismiss();
                }
            }
        }
    }

    private void OnCopyItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipRow row })
        {
            _host.CopyAsync(row);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipRow dataContext })
        {
            DeleteRow(dataContext);
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipRow dataContext })
        {
            TogglePin(dataContext);
        }
    }

    private void DeleteRow(ClipRow row)
    {
        ClipRow.ForgetThumbnail(row.ImagePath);
        _hidden.Add(row.Id);
        _loadedIds.Remove(row.Id);
        _host.Delete(row);
        int removedIndex = _rows.IndexOf(row);
        _rows.Remove(row);
        StampShortcuts();
        // 删除后把选中落到相邻行（删的是最后一行就往上挪），连续按 Del 不会断；
        // 列表已空则保持空选。
        if (removedIndex >= 0 && _rows.Count > 0)
        {
            ItemList.SelectedIndex = Math.Clamp(removedIndex, 0, _rows.Count - 1);
        }

        UpdateEmpty();
    }

    private void TogglePin(ClipRow row)
    {
        row.Pinned = !row.Pinned;
        _host.SetPinned(row.Id, row.Pinned);
        _rows.Remove(row);
        if (_filter != HistoryFilter.Pinned || row.Pinned)
        {
            InsertRow(row);
        }
        else
        {
            StampShortcuts();
            UpdateEmpty();
        }
    }

}
