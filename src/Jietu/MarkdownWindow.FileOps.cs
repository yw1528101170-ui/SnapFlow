using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Jietu;

public sealed partial class MarkdownWindow
{
    private async Task OpenWithProtectionAsync(string path)
    {
        if (!await ProtectDirtyAsync())
        {
            return;
        }

        await OpenPathAsync(path);
    }

    private async Task OpenPathAsync(string path)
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
                _host.Toast.Show(result.Message);
                return;
            }

            var text = result.Text;
            var encoding = result.Encoding;
            var restoredDraft = false;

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

    /// <summary>另存为：有内容就换路径重写，没内容也让用户先挑个位置。</summary>
    private async Task SaveAsAsync()
    {
        if (_session.Path is null && _session.Text.Length == 0)
        {
            UpdateStatus("空文档，无需另存");
            return;
        }

        await SyncEditorTextAsync();
        await SaveToNewPathAsync();
    }

    private async Task SaveAsync(bool silent = false, bool allowFallback = true)
    {
        await SyncEditorTextAsync();

        var wasUntitled = _session.Path is null;
        if (wasUntitled)
        {
            if (silent)
            {
                return;
            }

            var picked = await PickSavePathAsync();
            if (picked is null)
            {
                return;
            }

            MigrateDraftImagesIfNeeded(picked, _session.Text);
            _session.Rebind(picked, _session.Text, _session.Encoding);
            SyncDocumentFolder(picked);
            UpdateChrome();
        }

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

            await SaveDraftAsync();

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

        if (_session.Path is null)
        {
            MigrateDraftImagesIfNeeded(picked, _session.Text);
        }

        _session.Rebind(picked, _session.Text, _session.Encoding);
        SyncDocumentFolder(picked);
        UpdateChrome();
        await WriteAsync(silent: false, allowFallback: false);
    }

    private static void MigrateDraftImagesIfNeeded(string targetFilePath, string markdownText)
    {
        var targetFolder = Path.GetDirectoryName(targetFilePath);
        if (string.IsNullOrWhiteSpace(targetFolder))
        {
            return;
        }

        try
        {
            MarkdownFileStore.MigrateDraftImages(EditorBridge.DraftImageHostFolder, targetFolder, markdownText);
        }
        catch (Exception ex)
        {
            Log.Info("迁移草稿图片失败：" + ex.Message);
        }
    }

    private async Task SyncEditorTextAsync()
    {
        if (_bridge?.IsReady != true)
        {
            return;
        }

        var generation = _session.Generation;
        var latest = await _bridge.RequestTextAsync();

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
            return false;
        }

        return current.Value != expected;
    }

    private static bool IsSaveAsRecoverable(MarkdownFileError error) =>
        error is MarkdownFileError.AccessDenied
            or MarkdownFileError.ReadOnly
            or MarkdownFileError.Occupied
            or MarkdownFileError.InvalidPath;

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
            Content = "这篇笔记还没有保存到文件，继续切换会丢掉它。",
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
        picker.SuggestedFileName = !string.IsNullOrWhiteSpace(_suggestedFileName)
            ? _suggestedFileName
            : _session.Path is null
                ? "未命名笔记"
                : Path.GetFileNameWithoutExtension(_session.Path);
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private async Task CloseWithSaveAsync()
    {
        try
        {
            _autoSave?.Stop();

            if (_session.IsDirty)
            {
                if (_session.Path is null)
                {
                    if (!await ProtectDirtyAsync())
                    {
                        return;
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
        _suggestedFileName = null;
        _lastLoadedText = string.Empty;
        _pendingText = null;
        _metaTimer?.Stop();
        _restoreLastDone = false;
        SyncDocumentFolder(null);
        _bridge?.SetMarkdown(string.Empty);
        UpdateChrome();
        UpdateStatus("就绪");
        Dismiss();
    }

    // ── 最近打开与拖放打开 ────────────────────────────────────────────────

    private void OnRecentFlyoutOpening(object sender, object e)
    {
        RecentFlyout.Items.Clear();
        var recent = _host.Settings.RecentMarkdown;
        var added = 0;

        foreach (var path in recent)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            var targetPath = path;
            var item = new MenuFlyoutItem
            {
                Text = Path.GetFileName(targetPath),
            };
            ToolTipService.SetToolTip(item, targetPath);
            item.Click += (_, _) => _ = OpenWithProtectionAsync(targetPath);
            RecentFlyout.Items.Add(item);
            added++;
        }

        if (added == 0)
        {
            RecentFlyout.Items.Add(new MenuFlyoutItem
            {
                Text = "暂无最近打开的笔记",
                IsEnabled = false,
            });
            return;
        }

        RecentFlyout.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "清空最近记录" };
        clear.Click += (_, _) => _host.ClearRecentMarkdown();
        RecentFlyout.Items.Add(clear);
    }

    private async void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFile file && IsSupportedNoteExtension(file.FileType))
                {
                    e.AcceptedOperation = DataPackageOperation.Copy;
                    e.DragUIOverride.Caption = "打开笔记";
                    break;
                }
            }
        }
        catch
        {
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is StorageFile file && IsSupportedNoteExtension(file.FileType))
                {
                    await OpenWithProtectionAsync(file.Path);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private static bool IsSupportedNoteExtension(string? ext) =>
        string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ext, ".markdown", StringComparison.OrdinalIgnoreCase)
        || string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase);

    // ── 更多菜单：导出 PDF / HTML、另存为、定位文件夹 ─────────────────────

    private void OnMoreFlyoutOpening(object sender, object e)
    {
        var ready = _bridge?.IsReady == true;
        ExportPdfItem.IsEnabled = ready;
        ExportHtmlItem.IsEnabled = ready;
        OpenFolderItem.IsEnabled = !string.IsNullOrWhiteSpace(_session.Path) && File.Exists(_session.Path);
    }

    private void OnSaveAsClick(object sender, RoutedEventArgs e) => _ = SaveAsAsync();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var path = _session.Path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _host.Toast.Show("请先保存文件后再打开所在文件夹");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _host.Toast.Show("无法打开文件夹");
        }
    }

    private async void OnExportPdfClick(object sender, RoutedEventArgs e)
    {
        if (_bridge?.IsReady != true)
        {
            return;
        }

        var path = await PickExportPathAsync("PDF 文档", ".pdf");
        if (path is null)
        {
            return;
        }

        UpdateStatus("正在导出 PDF…");
        var ok = await _bridge.ExportPdfAsync(path);
        UpdateStatus(ok ? "已导出 PDF" : "导出 PDF 失败");
        _host.Toast.Show(ok ? $"已导出 PDF：{Path.GetFileName(path)}" : "导出 PDF 失败，请确认目标文件未被占用");
    }

    private async void OnExportHtmlClick(object sender, RoutedEventArgs e)
    {
        if (_bridge?.IsReady != true)
        {
            return;
        }

        var path = await PickExportPathAsync("HTML 网页", ".html");
        if (path is null)
        {
            return;
        }

        UpdateStatus("正在导出 HTML…");
        var body = await _bridge.RequestHtmlAsync();
        if (body is null)
        {
            UpdateStatus("导出 HTML 失败");
            _host.Toast.Show("无法读取渲染内容，请重试");
            return;
        }

        try
        {
            var title = _session.Path is null
                ? (_suggestedFileName ?? Untitled)
                : Path.GetFileNameWithoutExtension(_session.Path);
            var html = BuildStandaloneHtml(title, body);
            await File.WriteAllTextAsync(path, html, new System.Text.UTF8Encoding(false));
            UpdateStatus("已导出 HTML");
            _host.Toast.Show($"已导出 HTML：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            UpdateStatus("导出 HTML 失败");
            _host.Toast.Show("导出 HTML 失败：" + ex.Message);
        }
    }

    private async Task<string?> PickExportPathAsync(string label, string extension)
    {
        var picker = new FileSavePicker();
        picker.FileTypeChoices.Add(label, new List<string> { extension });
        picker.SuggestedFileName = !string.IsNullOrWhiteSpace(_suggestedFileName)
            ? _suggestedFileName
            : _session.Path is null
                ? "未命名笔记"
                : Path.GetFileNameWithoutExtension(_session.Path);
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private static string BuildStandaloneHtml(string title, string bodyHtml)
    {
        var safeTitle = System.Net.WebUtility.HtmlEncode(title);
        return $$"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{{safeTitle}}</title>
            <style>
              body { margin: 0; padding: 36px 24px 64px; background: #fff; color: #1e2126;
                     font: 16px/1.8 "Segoe UI Variable Text", "Microsoft YaHei UI", sans-serif; }
              main { max-width: 820px; margin: 0 auto; }
              h1, h2, h3, h4 { line-height: 1.35; margin: 1.4em 0 .6em; }
              h2 { border-bottom: 1px solid #e9ebef; padding-bottom: .3em; }
              pre, code { font-family: Consolas, "Cascadia Mono", monospace; background: #f6f7f9; border-radius: 6px; }
              code { padding: 2px 6px; font-size: .9em; }
              pre { padding: 14px 16px; overflow-x: auto; }
              pre code { padding: 0; background: transparent; }
              blockquote { margin: 1em 0; padding: 8px 16px; border-left: 3px solid #2f6bff; background: #f7f8fa; }
              table { border-collapse: collapse; width: 100%; margin: 1em 0; }
              th, td { border: 1px solid #e9ebef; padding: 8px 12px; text-align: left; }
              img { max-width: 100%; border-radius: 8px; }
              hr { border: 0; border-top: 1px solid #e9ebef; margin: 1.6em 0; }
            </style>
            </head>
            <body><main>{{bodyHtml}}</main></body>
            </html>
            """;
    }
}
