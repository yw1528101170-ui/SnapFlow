using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace Jietu;

public sealed partial class SettingsWindow : Window
{
    private readonly AppHost _host;
    private bool _allowClose;
    private bool _hiding;
    private bool _loading;

    private string _regionHotkey = AppSettings.DefaultRegionHotkey;
    private string _historyHotkey = AppSettings.DefaultHistoryHotkey;
    private string _vaultHotkey = AppSettings.DefaultVaultHotkey;
    private string _markdownHotkey = AppSettings.DefaultMarkdownHotkey;
    private readonly List<string> _ignoredProcesses = [];
    private Button? _recordingButton;

    // 保留天数防抖：NumberBox 每敲一位都会回调，攒到停顿后再落盘，避免连续写盘。
    // DispatcherQueueTimer 与 Windows.System 里的同名类型冲突，字段必须写全名。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _retentionTimer;
    private bool _restoringRetention;

    // OSD 仿真预览：由真实渲染器出图，切片式刷新（签名不变就不重绘）
    private DispatcherTimer? _osdPreviewTimer;
    private bool _osdPreviewRendering;
    private string _osdPreviewSignature = string.Empty;
    private ScrollViewer? _activePanel;

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush LightComboBgBrush = new(Color.FromArgb(0xD9, 0xFB, 0xFC, 0xFF));
    private static readonly SolidColorBrush DarkComboBgBrush = new(Color.FromArgb(0xEE, 0x1B, 0x20, 0x27));
    private static readonly SolidColorBrush LightComboBorderBrush = new(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkComboBorderBrush = new(Color.FromArgb(0x2E, 0xDC, 0xE6, 0xF2));

    private sealed class RunningAppItem
    {
        public required RunningApp App { get; init; }
        public required string ShortTitle { get; init; }
        public required string Detail { get; init; }
        public bool IsExcluded { get; init; }
    }

    private static DataTemplate? _runningAppItemTemplate;
    private bool _pickingRunningApp;

    /// <summary>标题栏分区标题：与侧栏导航项一一对应。</summary>
    private static readonly Dictionary<string, (string Title, string Subtitle)> SectionCaptions = new()
    {
        ["Hotkeys"] = ("快捷按键", "全局呼出与操作手势"),
        ["General"] = ("常规与自启", "启动、存储与显示器策略"),
        ["Clipboard"] = ("剪贴板历史", "保留期限与隐私过滤"),
        ["Osd"] = ("性能监视器", "屏幕悬浮挂件 OSD"),
        ["Vault"] = ("密码库", "本地加密凭据与自动填充"),
        ["About"] = ("关于 SnapFlow", "版本信息与开源许可"),
    };

    public SettingsWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowChrome.Apply(this, TitleBar, Root);
        GlassOverlays.Glassify(ErrorBar);
        AppWindow.Resize(new SizeInt32(824, 648));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var scale = ScreenUtil.WindowScale(WinRT.Interop.WindowNative.GetWindowHandle(this));
            presenter.PreferredMinimumWidth = (int)Math.Round(760 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(560 * scale);
        }

        AppWindow.Closing += (_, e) =>
        {
            if (_allowClose || _hiding)
            {
                return;
            }

            e.Cancel = true;
            Dismiss();
        };

        OsdPreviewStage.SizeChanged += (_, _) => RefreshOsdPreview();
        SettingsNav.SelectedItem = NavGeneral;
        _host.SettingsChanged += OnHostSettingsChanged;

        // 关于页与侧栏版本号跟随程序集（csproj 的 <Version>），升版时无需改这里。
        var ver = GetType().Assembly.GetName().Version;
        var verText = ver is null ? "?" : ver.ToString(3);
        AboutVersionText.Text = $"版本 {verText} · Windows App SDK & .NET 10";
        SidebarVersionText.Text = $"v{verText} · 设置中枢";
    }

    public void AllowClose() => _allowClose = true;

    public void Show(string? error)
    {
        LoadFromSettings(error);
        if ((SettingsNav.SelectedItem as NavigationViewItem)?.Tag as string == "Osd")
        {
            StartOsdPreview();
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.MoveAndResize(ScreenUtil.PlaceNearCursor(hwnd, 824, 648));
        Motion.WindowIn(Root);
        Activate();
    }

    private void OnHostSettingsChanged()
    {
        if (AppWindow.IsVisible)
        {
            LoadFromSettings(null);
        }
    }

    private void LoadFromSettings(string? error)
    {
        _loading = true;
        try
        {
            EndRecording();
            var settings = _host.Settings;

            _regionHotkey = settings.RegionHotkey;
            _historyHotkey = settings.HistoryHotkey;
            _vaultHotkey = settings.VaultHotkey;
            _markdownHotkey = settings.MarkdownHotkey;
            RenderHotkeyKeycaps();

            RetentionBox.Value = settings.RetentionDays;
            StartupSwitch.IsOn = settings.RunAtStartup;
            SaveSwitch.IsOn = settings.SaveScreenshots;
            TerminalSwitch.IsOn = settings.RecordTerminals;
            OsdSwitch.IsOn = settings.ShowOsd;
            OsdHideOnCaptureSwitch.IsOn = settings.OsdHideOnCapture;
            UpdateOsdPreviewPosition();
            OsdDisplayBox.SelectedIndex = string.Equals(settings.OsdDisplay, "FollowCursor", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            MultiMonitorModeBox.SelectedIndex = settings.MultiMonitorCaptureMode switch
            {
                "AllMonitors" => 1,
                "ActiveMonitor" => 2,
                _ => 0
            };
            FolderBox.Text = string.IsNullOrWhiteSpace(settings.SaveFolder) ? ScreenshotFiles.DefaultFolder : settings.SaveFolder;
            if ((SettingsNav.SelectedItem as NavigationViewItem)?.Tag as string == "Vault")
            {
                RefreshVaultSection();
            }

            _ignoredProcesses.Clear();
            _ignoredProcesses.AddRange(settings.IgnoredProcesses);
            RenderIgnoreChips();

            UpdateFolderEnabled();
            ShowError(error);
        }
        finally
        {
            // 中途任何一步抛异常都要把 _loading 收回来，否则设置页会永久失联（改什么都不保存）。
            _loading = false;
        }
    }

    public void Dismiss()
    {
        // 防抖中的保留天数改动先落盘再隐窗，避免刚敲完数字就关窗导致改动被吞掉；保存失败时留住窗口让用户看到错误。
        if (_retentionTimer is { IsRunning: true })
        {
            _retentionTimer.Stop();
            if (!ApplyAndSave())
            {
                return;
            }
        }

        StopOsdPreview();
        _hiding = true;
        EndRecording();
        AppWindow.Hide();
        _hiding = false;
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recordingButton != null)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                EndRecording();
                RenderHotkeyKeycaps();
                ShowError(null);
            }
            return;
        }

        if (e.Key == VirtualKey.Escape || (e.Key == VirtualKey.W && Down(VirtualKey.Control)))
        {
            e.Handled = true;
            Dismiss();
        }
    }

    private void OnSettingToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ApplyAndSave();
    }

    private void OnSaveToggled(object sender, RoutedEventArgs e)
    {
        UpdateFolderEnabled();
        if (_loading) return;
        ApplyAndSave();
    }

    /// <summary>
    /// NumberBox 内层输入框在框架模板里写死了 NumberBoxTextBoxStyle（本版本框架模板内部
    /// 的资源引用不回落到应用资源，覆盖键不生效），聚焦时会被切成框架白底。
    /// 加载后直接在视觉树里找到内层 TextBox 换成玻璃样式，一步到位。
    /// </summary>
    private void OnRetentionBoxLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (FindFirst<TextBox>(RetentionBox) is not { } inner)
            {
                return;
            }

            inner.Style = (Style)Application.Current.Resources["GlassBoxInnerStyle"];
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private void OnRetentionChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || _restoringRetention) return;

        if (double.IsNaN(args.NewValue) || double.IsInfinity(args.NewValue))
        {
            // 清空输入框时 NumberBox 会给出 NaN：提示后恢复成已保存的值，绝不把脏值提交出去。
            _retentionTimer?.Stop();
            _restoringRetention = true;
            try
            {
                RetentionBox.Value = Math.Clamp(_host.Settings.RetentionDays, AppSettings.MinRetentionDays, AppSettings.MaxRetentionDays);
            }
            finally
            {
                _restoringRetention = false;
            }

            ShowError("保留天数必须是 1~3650 的整数");
            return;
        }

        _retentionTimer ??= CreateRetentionTimer();
        _retentionTimer.Stop();
        _retentionTimer.Start();
    }

    /// <summary>保留天数的 600ms 防抖定时器：每次改动重置，停顿后才 ApplyAndSave。</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateRetentionTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(600);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => ApplyAndSave();
        return timer;
    }

    private void UpdateFolderEnabled()
    {
        var enabled = SaveSwitch.IsOn;
        // 除了禁用控件，整行一起降不透明度：让「目录跟着自动保存走」的联动一眼可见
        FolderRow.Opacity = enabled ? 1 : 0.45;
        FolderBox.IsEnabled = enabled;
        BrowseButton.IsEnabled = enabled;
        OpenFolderButton.IsEnabled = enabled;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var path = FolderBox.Text;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = ScreenshotFiles.DefaultFolder;
        }

        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Info("打开文件夹失败：" + ex.Message);
        }
    }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null)
            {
                return;
            }

            FolderBox.Text = folder.Path;
            SaveSwitch.IsOn = true;
            UpdateFolderEnabled();
            ApplyAndSave();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private void OnNewIgnoreKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            AddIgnoreProcess();
            e.Handled = true;
        }
    }

    private void OnAddIgnoreClick(object sender, RoutedEventArgs e)
    {
        AddIgnoreProcess();
    }

    /// <summary>输入框这条路：校验 + 明确反馈，避免「点了没反应」看起来像个假按钮。</summary>
    private void AddIgnoreProcess()
    {
        var raw = NewIgnoreInput.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            NewIgnoreInput.Focus(FocusState.Programmatic);
            return;
        }

        if (TryAddIgnore(raw, out var message))
        {
            NewIgnoreInput.Text = "";
            RenderIgnoreChips();
            ApplyAndSave();
        }

        _host.Toast.Show(message);
    }

    /// <summary>
    /// 把一条输入并进排除列表。归一化与匹配都走 ProcessNames，保证「设置页加进去的」和
    /// 「剪贴板拦截时比对的」是同一套规则（粘贴完整路径、少写 .exe、别名换名都不会失效）。
    /// </summary>
    private bool TryAddIgnore(string raw, out string message)
    {
        var name = ProcessNames.NormalizeOne(raw);
        if (name.Length == 0)
        {
            message = "看不懂这个程序名：填文件名即可，例如 notepad.exe，也可以直接粘贴完整路径。";
            return false;
        }

        if (ProcessNames.CoveredBy(_ignoredProcesses, name))
        {
            message = $"{name} 已经在排除列表里了。";
            return false;
        }

        if (_ignoredProcesses.Count >= ProcessNames.MaxEntries)
        {
            message = $"最多排除 {ProcessNames.MaxEntries} 个程序，先移除几个再加。";
            return false;
        }

        _ignoredProcesses.Add(name);
        message = $"已排除 {name}，之后从它复制的内容不再进入历史{DescribeAliases(name)}。";
        return true;
    }

    /// <summary>别名提示：微信这类换过进程名的软件，排一个等于排两个，得让用户知道。</summary>
    private static string DescribeAliases(string name)
    {
        var aliases = ProcessNames.AliasesOf(name);
        return aliases.Count == 0 ? "" : $"（同时覆盖 {string.Join("、", aliases)}）";
    }

    private void RenderIgnoreChips()
    {
        IgnoreChipsContainer.Children.Clear();
        var hasItems = _ignoredProcesses.Count > 0;
        IgnoreChipsContainer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        IgnoreEmptyHint.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        foreach (var item in _ignoredProcesses)
        {
            var proc = item;
            var chip = new Border
            {
                Style = (Style)Application.Current.Resources["TagChipItemStyle"],
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = proc,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var removeBtn = new Button
            {
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                Background = TransparentBrush,
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] },
            };
            ToolTipService.SetToolTip(removeBtn, "移除此程序");
            removeBtn.Click += (_, _) =>
            {
                _ignoredProcesses.Remove(proc);
                RenderIgnoreChips();
                ApplyAndSave();
                _host.Toast.Show($"已恢复记录：{proc} 的复制会重新进入历史。");
            };
            sp.Children.Add(removeBtn);
            chip.Child = sp;
            var aliases = ProcessNames.AliasesOf(proc);
            if (aliases.Count > 0)
            {
                ToolTipService.SetToolTip(chip, $"同时覆盖 {string.Join("、", aliases)}");
            }

            IgnoreChipsContainer.Children.Add(chip);
        }

        // 快捷添加胶囊与列表状态同步：已排除的置灰，避免点了没反应的「假按钮」
        SyncQuickChip(WeChatQuickChip, "WeChat.exe");
        SyncQuickChip(TerminalQuickChip, "WindowsTerminal.exe");
        SyncQuickChip(OnePasswordQuickChip, "1Password.exe");
    }

    private void SyncQuickChip(Button chip, string proc)
    {
        // 别名同源也算已排除：微信 3.x/4.x 换过进程名，别让人以为「快捷添加点了没反应」。
        var added = ProcessNames.CoveredBy(_ignoredProcesses, proc);
        chip.IsEnabled = !added;
        ToolTipService.SetToolTip(chip, added ? "已在排除列表中" : $"一键排除 {proc}");
    }

    private bool ApplyAndSave(bool? vaultBrowserIntegration = null)
    {
        if (_loading) return true;

        var retention = RetentionBox.Value;
        if (double.IsNaN(retention) || double.IsInfinity(retention))
        {
            // 输入框被清空时给 NaN，(int)NaN 会变成脏值，这里用当前生效值兜底。
            retention = _host.Settings.RetentionDays;
        }

        // 从当前生效配置克隆后再覆写设置页控件字段，防止遗漏 Markdown 等非设置页字段被重置为默认值。
        var next = _host.Settings.Clone();
        next.RegionHotkey = _regionHotkey.Trim();
        next.HistoryHotkey = _historyHotkey.Trim();
        next.VaultHotkey = _vaultHotkey.Trim();
        next.MarkdownHotkey = _markdownHotkey.Trim();
        next.VaultLockMinutes = VaultLockBox.SelectedItem is ComboBoxItem lockItem && int.TryParse(lockItem.Tag?.ToString(), out var lockMinutes) ? lockMinutes : 5;
        if (vaultBrowserIntegration.HasValue)
        {
            next.VaultBrowserIntegration = vaultBrowserIntegration.Value;
        }

        next.RetentionDays = (int)Math.Clamp(Math.Round(retention), AppSettings.MinRetentionDays, AppSettings.MaxRetentionDays);
        next.Paused = _host.IsPaused;
        next.RunAtStartup = StartupSwitch.IsOn;
        next.SaveScreenshots = SaveSwitch.IsOn;
        next.RecordTerminals = TerminalSwitch.IsOn;
        next.SaveFolder = FolderBox.Text.Trim();
        next.IgnoredProcesses = _ignoredProcesses.ToList();
        next.ShowOsd = OsdSwitch.IsOn;
        next.OsdDisplay = (OsdDisplayBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Primary";
        next.OsdHideOnCapture = OsdHideOnCaptureSwitch.IsOn;
        next.MultiMonitorCaptureMode = (MultiMonitorModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";

        var error = _host.TryApply(next);
        if (error != null)
        {
            // 热键非法会让整页保存失败；回滚到已生效的值，避免一次误录把后面所有保存都锁死。
            _regionHotkey = _host.Settings.RegionHotkey;
            _historyHotkey = _host.Settings.HistoryHotkey;
            _vaultHotkey = _host.Settings.VaultHotkey;
            _markdownHotkey = _host.Settings.MarkdownHotkey;
            RenderHotkeyKeycaps();
        }

        ShowError(error);
        return error == null;
    }

    /// <summary>
    /// ComboBox 的下拉面板是 Popup 里另起的一层，控件本地 Resources 覆盖不到它（实测无效），
    /// 所以在每次展开时把 Popup 的底面板改成玻璃薄面，跟 Flyout 一致。
    /// </summary>
    private void OnComboDropDownOpened(object sender, object e)
    {
        try
        {
            if (sender is not ComboBox box) return;
            var popup = FindFirst<Popup>(box);
            if (popup?.Child is not FrameworkElement child)
            {
                return;
            }

            var panel = child is Border b ? b : FindFirst<Border>(child);
            if (panel is null)
            {
                return;
            }

            var light = box.ActualTheme == ElementTheme.Light;
            panel.Background = light ? LightComboBgBrush : DarkComboBgBrush;
            panel.BorderBrush = light ? LightComboBorderBrush : DarkComboBorderBrush;
            panel.BorderThickness = new Thickness(1);
            panel.CornerRadius = new CornerRadius(10);

            // 面板里还套着不透明的 ListView / ScrollViewer 底，不清掉玻璃还是看不见
            ClearOpaqueBackdrops(child);
        }
        catch (Exception ex)
        {
            Log.Error($"下拉面板着色失败：{ex.Message}");
        }
    }

    private static void ClearOpaqueBackdrops(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var node = VisualTreeHelper.GetChild(root, i);
            if (node is Panel panel) panel.Background = null;
            if (node is Control control && node is not ComboBoxItem) control.Background = null;
            ClearOpaqueBackdrops(node);
        }
    }

    private static T? FindFirst<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            var nested = FindFirst<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void ShowError(string? error)
    {
        ErrorBar.Message = error ?? "";
        ErrorBar.IsOpen = !string.IsNullOrEmpty(error);
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag)
        {
            return;
        }

        var panels = new (string Tag, ScrollViewer Panel)[]
        {
            ("General", PanelGeneral),
            ("Hotkeys", PanelHotkeys),
            ("Clipboard", PanelClipboard),
            ("Osd", PanelOsd),
            ("Vault", PanelVault),
            ("About", PanelAbout),
        };

        ScrollViewer? revealed = null;
        ScrollViewer? leaving = _activePanel;
        int from = -1;
        int to = -1;
        for (int i = 0; i < panels.Length; i++)
        {
            var (panelTag, panel) = panels[i];
            if (ReferenceEquals(panel, leaving))
            {
                from = i;
            }

            if (panelTag == tag)
            {
                revealed = panel;
                to = i;
            }
        }

        // 切换方向决定滑动方向：往下切内容从下方来，往上切则相反
        int direction = to >= from ? 1 : -1;
        _activePanel = revealed;

        // 快速连点切页时可能有上一个未播完离场的旧面板，除本次 leaving/revealed 外一律立刻收起防叠层。
        foreach (var (_, panel) in panels)
        {
            if (panel.Visibility == Visibility.Visible && !ReferenceEquals(panel, revealed) && !ReferenceEquals(panel, leaving))
            {
                panel.Visibility = Visibility.Collapsed;
                Motion.Snap(panel, 1);
                Motion.Prep(panel).TranslateY = 0;
            }
        }

        if (leaving != null && !ReferenceEquals(leaving, revealed))
        {
            AnimatePanelOut(leaving, direction);
        }

        UpdateSectionCaption(tag);
        if (tag == "Vault")
        {
            RefreshVaultSection();
        }

        if (tag == "Osd")
        {
            StartOsdPreview();
        }
        else
        {
            StopOsdPreview();
        }

        if (revealed != null)
        {
            AnimatePanelIn(revealed, direction);
        }
    }

    /// <summary>
    /// 离场：先淡出并朝切换方向轻推 6px，结束后才折叠，
    /// 这样两个面板才是「交接」而不是「硬切」。
    /// </summary>
    private void AnimatePanelOut(ScrollViewer panel, int direction)
    {
        var transform = Motion.Prep(panel);
        double startY = transform.TranslateY;
        Motion.Fade(panel, 1, 0, 120, Motion.EaseIn, completed: () =>
        {
            // 快速来回切时它可能已被重新选中，此时不要把它折叠掉
            if (!ReferenceEquals(_activePanel, panel))
            {
                panel.Visibility = Visibility.Collapsed;
                transform.TranslateY = 0;
                Motion.Snap(panel, 1);
            }
        });
        Motion.MoveY(panel, transform, startY, -6 * direction, 130, Motion.EaseIn);
    }

    /// <summary>入场：面板整体从切换方向滑入，组卡片再按序错峰浮现。</summary>
    private void AnimatePanelIn(ScrollViewer panel, int direction)
    {
        panel.Visibility = Visibility.Visible;
        panel.ChangeView(null, 0, null, true);
        var transform = Motion.Prep(panel);
        transform.TranslateY = 10 * direction;
        Motion.Fade(panel, 0, 1, 120, Motion.Ease);
        Motion.MoveY(panel, transform, 10 * direction, 0, 330, Motion.Ease);
        RevealPanel(panel);
    }

    /// <summary>标题栏分区标题：淡入 + 轻微上浮，与内容切换保持同一节奏。</summary>
    private void UpdateSectionCaption(string tag)
    {
        if (!SectionCaptions.TryGetValue(tag, out var caption))
        {
            return;
        }

        SectionTitleBlock.Text = caption.Title;
        SectionSubtitleBlock.Text = caption.Subtitle;
        var transform = Motion.Prep(SectionTitleHost);
        transform.TranslateY = 7;
        Motion.Fade(SectionTitleHost, 0, 1, 210, Motion.Ease);
        Motion.MoveY(SectionTitleHost, transform, 7, 0, 340, Motion.Ease);
    }

    /// <summary>分组卡片依次错峰浮现，复刻 Apple 设置页的切页手感。</summary>
    private void RevealPanel(ScrollViewer panel)
    {
        if (panel.Content is not Panel host)
        {
            return;
        }

        for (var i = 0; i < host.Children.Count; i++)
        {
            if (host.Children[i] is FrameworkElement group)
            {
                Motion.RowIn(group, i);
            }
        }
    }

    private void OnQuickIgnoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string proc || string.IsNullOrWhiteSpace(proc))
        {
            return;
        }

        if (TryAddIgnore(proc, out var message))
        {
            RenderIgnoreChips();
            ApplyAndSave();
        }

        _host.Toast.Show(message);
    }

    /// <summary>点选列表：列出当前带窗口的程序，点一下就把它加进排除名单，不用知道 exe 叫什么。</summary>
    private async void OnPickRunningApp(object sender, RoutedEventArgs e)
    {
        if (_pickingRunningApp)
        {
            return;
        }

        _pickingRunningApp = true;
        try
        {
            var apps = await Task.Run(() => RunningApps.List());
            var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
            var root = new StackPanel { Spacing = 8, Width = 380 };
            root.Children.Add(new TextBlock
            {
                Text = "点一下即可排除；之后从该程序复制的内容不会进入历史。",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            });

            if (apps.Count == 0)
            {
                root.Children.Add(new TextBlock
                {
                    Text = "没有检测到带窗口的运行中程序。把那个程序打开后再来选一次即可。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            else
            {
                _runningAppItemTemplate ??= (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
                    <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                        <Grid ColumnDefinitions="*,Auto" ColumnSpacing="10" Padding="4,4">
                            <TextBlock Text="{Binding ShortTitle}" FontSize="12.5" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                            <TextBlock Grid.Column="1" Text="{Binding Detail}" FontSize="11" Opacity="0.6" VerticalAlignment="Center"/>
                        </Grid>
                    </DataTemplate>
                    """);

                var rows = apps.Select(app =>
                {
                    var excluded = ProcessNames.CoveredBy(_ignoredProcesses, app.ExeName);
                    return new RunningAppItem
                    {
                        App = app,
                        ShortTitle = Shorten(app.Display, 22),
                        Detail = excluded ? $"{app.ExeName}（已排除）" : app.ExeName,
                        IsExcluded = excluded,
                    };
                }).ToList();

                var listView = new ListView
                {
                    MaxHeight = 300,
                    SelectionMode = ListViewSelectionMode.None,
                    IsItemClickEnabled = true,
                    ItemTemplate = _runningAppItemTemplate,
                    ItemsSource = rows,
                };
                listView.ItemClick += (_, args) =>
                {
                    if (args.ClickedItem is not RunningAppItem item)
                    {
                        return;
                    }

                    if (item.IsExcluded)
                    {
                        _host.Toast.Show($"已在排除列表中：{item.App.ExeName}");
                        return;
                    }

                    flyout.Hide();
                    if (TryAddIgnore(item.App.ExeName, out var message))
                    {
                        RenderIgnoreChips();
                        ApplyAndSave();
                    }

                    _host.Toast.Show(message);
                };

                root.Children.Add(listView);
            }

            flyout.Content = root;
            flyout.ShowAt(PickRunningAppButton);
        }
        finally
        {
            _pickingRunningApp = false;
        }
    }

    private static string Shorten(string text, int max)
        => text.Length <= max ? text : text[..(max - 1)] + "…";
}