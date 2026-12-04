using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Jietu;

public sealed partial class HistoryWindow
{
    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (!IsInsideButton(e.OriginalSource as DependencyObject) && e.ClickedItem is ClipRow row)
        {
            _host.PasteAsync(row);
        }
    }

    private void OnItemRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: var dataContext } element)
        {
            return;
        }

        if (dataContext is not ClipRow row)
        {
            return;
        }

        e.Handled = true;
        ItemList.SelectedItem = row;
        MenuFlyout flyout = new MenuFlyout();

        // ① 主操作：最高频，固定在最上面
        flyout.Items.Add(MenuItem("粘贴", MenuGlyph.Paste, () => _host.PasteAsync(row), "↵"));
        flyout.Items.Add(MenuItem("复制", MenuGlyph.Copy, () => _host.CopyAsync(row), "Ctrl+C"));
        if (row.Kind == ClipKind.Rich)
        {
            flyout.Items.Add(MenuItem("粘贴纯文本", MenuGlyph.PlainText, () => _host.PastePlainAsync(row), "Shift+↵"));
        }

        // ② 内容工具：随笔记录类型变化
        var tools = new List<MenuFlyoutItem>();
        if (row.IsImage)
        {
            if (row.HasRecognizedText)
            {
                tools.Add(MenuItem("查看识别文字", MenuGlyph.Text, () => ToggleRowPreview(row), "Space"));
                tools.Add(MenuItem("复制识别文字", MenuGlyph.Copy, () => _host.CopyRecognizedTextAsync(row)));
                // 菜单回调是同步 Action 无法 await：触发即忘，各方法内部已捕获异常
                tools.Add(MenuItem("提取为代码块", MenuGlyph.Code, () => { _ = CopyAsCodeBlockAsync(row); }));
                tools.Add(MenuItem("重新识别文字", MenuGlyph.Refresh, () => { _ = TriggerOcrAsync(row, true); }));
            }
            else if (!string.IsNullOrEmpty(row.ImagePath))
            {
                // 菜单回调是同步 Action 无法 await：触发即忘，OCR 内部已捕获异常
                tools.Add(MenuItem("提取文字 (OCR)", MenuGlyph.Text, () => { _ = TriggerOcrAsync(row); }));
            }
        }
        else
        {
            tools.Add(MenuItem("查看全文", MenuGlyph.Document, () => ToggleRowPreview(row), "Space"));
            tools.Add(MenuItem("复制为代码块", MenuGlyph.Code, () => { _ = CopyTextAsCodeBlockAsync(row); }));
        }

        if (row.Kind == ClipKind.File)
        {
            tools.Add(MenuItem("复制路径", MenuGlyph.Folder, () => _host.CopyPathAsync(row)));
        }

        AppendGroup(flyout, tools);

        // ③ 输出到桌面
        var extras = new List<MenuFlyoutItem>();
        if (row.IsImage && !string.IsNullOrEmpty(row.ImagePath))
        {
            extras.Add(MenuItem("钉在桌面", MenuGlyph.Display, () => _host.PinFile(row.ImagePath)));
        }
        else if (!string.IsNullOrEmpty(row.Preview))
        {
            extras.Add(MenuItem("钉在桌面为便签", MenuGlyph.Display, () => { _ = PinTextAsync(row); }));
        }

        AppendGroup(flyout, extras);

        // ④ 状态与危险操作：固定/删除永远在最后，删除标红
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(MenuItem(row.Pinned ? "取消固定" : "固定", MenuGlyph.Pin, () => TogglePin(row)));
        MenuFlyoutItem deleteItem = MenuItem("删除", MenuGlyph.Delete, () => DeleteRow(row), "Del");
        if (CriticalBrush() is { } critical)
        {
            deleteItem.Foreground = critical;
            if (deleteItem.Icon is FontIcon criticalIcon)
            {
                criticalIcon.Foreground = critical;
            }
        }
        flyout.Items.Add(deleteItem);
        flyout.ShowAt(element, e.GetPosition(element));
    }

    /// <summary>一组菜单项之间插分隔线，空组直接跳过。</summary>
    private static void AppendGroup(MenuFlyout flyout, List<MenuFlyoutItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (flyout.Items.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        foreach (MenuFlyoutItem item in items)
        {
            flyout.Items.Add(item);
        }
    }

    /// <summary>菜单项统一带图标，并把窗口里真实可用的快捷键写在右侧。</summary>
    private static MenuFlyoutItem MenuItem(string text, string glyph, Action action, string? accelerator = null)
    {
        MenuFlyoutItem item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph, FontSize = 14 },
        };
        if (!string.IsNullOrEmpty(accelerator))
        {
            item.KeyboardAcceleratorTextOverride = accelerator;
        }

        item.Click += (object _, RoutedEventArgs _) =>
        {
            action();
        };
        return item;
    }

    /// <summary>删除项用的系统告警色，缺资源时返回 null（保持默认前景色）。</summary>
    private static Brush? CriticalBrush()
    {
        return Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out object? value)
            && value is Brush brush
            ? brush
            : null;
    }

    private static class MenuGlyph
    {
        public const string Paste = "\uE77F";
        public const string Copy = "\uE8C8";
        public const string PlainText = "\uE8E9";
        public const string Document = "\uE8A5";
        public const string Text = "\uE8FD";
        public const string Code = "\uE943";
        public const string Refresh = "\uE117";
        public const string Display = "\uE7F4";
        public const string Pin = "\uE840";
        public const string Folder = "\uE8B7";
        public const string Delete = "\uE74D";
    }

    private async Task CopyAsCodeBlockAsync(ClipRow row)
    {
        try
        {
            string? rawText = row.RecognizedText ?? await Task.Run(() => _host.ReadText(row.Id));
            if (string.IsNullOrWhiteSpace(rawText) && !string.IsNullOrEmpty(row.ImagePath))
            {
                rawText = await OcrService.ReadAsync(await File.ReadAllBytesAsync(row.ImagePath));
            }
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                CodeExtractResult codeExtractResult = await Task.Run(() => CodeExtractService.Process(rawText));
                _host.CopyCodeMarkdown(codeExtractResult.Markdown, codeExtractResult.Language);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private async Task PinTextAsync(ClipRow row)
    {
        try
        {
            string? noteText = await Task.Run(() => _host.ReadText(row.Id));
            if (string.IsNullOrWhiteSpace(noteText))
            {
                noteText = row.Preview;
            }
            if (!string.IsNullOrEmpty(noteText))
            {
                _host.PinText(noteText);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private async Task CopyTextAsCodeBlockAsync(ClipRow row)
    {
        try
        {
            string? content = await Task.Run(() => _host.ReadText(row.Id));
            if (string.IsNullOrWhiteSpace(content))
            {
                content = row.Preview;
            }
            if (!string.IsNullOrWhiteSpace(content))
            {
                CodeExtractResult codeExtractResult = await Task.Run(() => CodeExtractService.Process(content));
                _host.CopyCodeMarkdown(codeExtractResult.Markdown, codeExtractResult.Language);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private async Task TriggerOcrAsync(ClipRow row, bool force = false)
    {
        if (string.IsNullOrEmpty(row.ImagePath) || !File.Exists(row.ImagePath))
        {
            return;
        }
        try
        {
            byte[] png = await File.ReadAllBytesAsync(row.ImagePath);
            _host.RecognizeImage(row.Id, png, force);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Button)
            {
                return true;
            }
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool searchBoxFocused = SearchBox.FocusState != FocusState.Unfocused;
        bool searchHasText = searchBoxFocused && SearchBox.Text.Length > 0;

        // 空格在列表有焦点时默认会被 ListView 转成 ItemClick（直接粘贴），必须在隧道路由先切为预览切换；
        // 搜索框里正在输入文字时不拦截空格。
        if (e.Key == VirtualKey.Space && !searchHasText)
        {
            if (ItemList.SelectedItem is ClipRow previewRow)
            {
                ToggleRowPreview(previewRow);
                e.Handled = true;
            }

            return;
        }

        // 焦点在搜索框时，Delete / Ctrl+C 会被 TextBox 自己先吃掉（哪怕框里是空的），
        // 用方向键高亮了一行却删不掉、复制不了。这里在隧道路由阶段先接一手；
        // 框里有文字时照常交给 TextBox 删字/复制文本。
        if (!searchBoxFocused || searchHasText)
        {
            return;
        }

        if (e.Key == VirtualKey.Delete)
        {
            if (ItemList.SelectedItem is ClipRow row)
            {
                DeleteRow(row);
                e.Handled = true;
            }
        }
        else if (e.Key == VirtualKey.C && IsCtrlDown())
        {
            if (ItemList.SelectedItem is ClipRow selected)
            {
                _host.CopyAsync(selected);
                e.Handled = true;
            }
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool searchBoxFocused = SearchBox.FocusState != FocusState.Unfocused;
        // 方向键选完行后焦点仍在搜索框，所以 Del / Ctrl+C / Space 不能在“搜索框有焦点”
        // 时一律拦掉，否则列表里已经高亮了一行却删不掉、复制不了、看不清全文。
        // 只有搜索框里确实有文字时才让给输入框自己处理。
        bool listShortcutAllowed = !searchBoxFocused || SearchBox.Text.Length == 0;
        if (e.Key == VirtualKey.Escape)
        {
            if (_previewExplicitlyOpened || _previewOpen)
            {
                _previewExplicitlyOpened = false;
                HidePreview();
                e.Handled = true;
            }
            else
            {
                Dismiss();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == VirtualKey.Space && listShortcutAllowed)
        {
            if (ItemList.SelectedItem is ClipRow row)
            {
                ToggleRowPreview(row);
                e.Handled = true;
            }
            return;
        }
        VirtualKey key = e.Key;
        if (key == VirtualKey.Up || key == VirtualKey.Down)
        {
            MoveSelection((e.Key == VirtualKey.Down) ? 1 : (-1));
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete && listShortcutAllowed)
        {
            if (ItemList.SelectedItem is ClipRow row)
            {
                DeleteRow(row);
            }
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.C && IsCtrlDown() && listShortcutAllowed)
        {
            if (ItemList.SelectedItem is ClipRow row)
            {
                _host.CopyAsync(row);
            }
            e.Handled = true;
        }
        else
        {
            if (e.Key != VirtualKey.Enter)
            {
                return;
            }
            ClipRow? target = (ItemList.SelectedItem as ClipRow) ?? _rows.FirstOrDefault();
            if (target != null)
            {
                if (!IsShiftDown())
                {
                    _host.PasteAsync(target);
                }
                else
                {
                    _host.PastePlainAsync(target);
                }
            }
            e.Handled = true;
        }
    }

    private void OnPreviewKey(object sender, KeyRoutedEventArgs e)
    {
        bool ctrlDown = IsCtrlDown();
        bool altDown = (NativeMethods.GetKeyState(18) & 0x8000) != 0;
        bool plainNumberAllowed = !(FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox) && !ctrlDown && !altDown;
        if ((ctrlDown || altDown || plainNumberAllowed) && TryShortcutIndex(e.Key, out var index) && index < _rows.Count)
        {
            e.Handled = true;
            _host.PasteAsync(_rows[index]);
        }
    }

    private static bool TryShortcutIndex(VirtualKey key, out int index)
    {
        int digitIndex;
        switch (key)
        {
        case VirtualKey.Number1:
        case VirtualKey.NumberPad1:
            digitIndex = 0;
            break;
        case VirtualKey.Number2:
        case VirtualKey.NumberPad2:
            digitIndex = 1;
            break;
        case VirtualKey.Number3:
        case VirtualKey.NumberPad3:
            digitIndex = 2;
            break;
        case VirtualKey.Number4:
        case VirtualKey.NumberPad4:
            digitIndex = 3;
            break;
        case VirtualKey.Number5:
        case VirtualKey.NumberPad5:
            digitIndex = 4;
            break;
        case VirtualKey.Number6:
        case VirtualKey.NumberPad6:
            digitIndex = 5;
            break;
        case VirtualKey.Number7:
        case VirtualKey.NumberPad7:
            digitIndex = 6;
            break;
        case VirtualKey.Number8:
        case VirtualKey.NumberPad8:
            digitIndex = 7;
            break;
        case VirtualKey.Number9:
        case VirtualKey.NumberPad9:
            digitIndex = 8;
            break;
        default:
            digitIndex = -1;
            break;
        }
        index = digitIndex;
        return index >= 0;
    }

    private void MoveSelection(int delta)
    {
        if (_rows.Count != 0)
        {
            int selectedIndex = ItemList.SelectedIndex;
            selectedIndex = ((selectedIndex >= 0) ? Math.Clamp(selectedIndex + delta, 0, _rows.Count - 1) : ((delta <= 0) ? (_rows.Count - 1) : 0));
            ClipRow item = _rows[selectedIndex];
            ItemList.SelectedIndex = selectedIndex;
            ItemList.ScrollIntoView(item);
        }
    }

    private static bool IsCtrlDown()
    {
        return InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
    }

    private static bool IsShiftDown()
    {
        return InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
    }

    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ClipRow row)
        {
            return;
        }
        // 触发即忘：缩略图加载内部已捕获异常，容器回调不等它
        _ = row.EnsureThumbnailAsync();
        // 容器回收后会带着上一行的悬停状态，重新绑定时先归零
        if (args.Phase == 0 && args.ItemContainer is FrameworkElement container)
        {
            FrameworkElement? panel = FindByTag(container, RowActionsTag);
            if (panel != null)
            {
                Motion.Snap(panel, ReferenceEquals(args.Item, ItemList.SelectedItem) ? 1 : 0);
            }
        }
        if (args.Phase == 0 && _entranceBudget > 0)
        {
            _entranceBudget--;
            Motion.RowIn(args.ItemContainer, 14 - _entranceBudget);
        }
    }

}
