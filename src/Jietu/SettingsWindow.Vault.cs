using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Jietu;

/// <summary>SettingsWindow 的「密码库与浏览器自动填充集成」部分（partial）。</summary>
public sealed partial class SettingsWindow
{
    private string? _lastConfiguredExtId;
    private bool _lastBrowserIntegrationEnabled;

    /// <summary>从会话实时取状态（打开/锁定随时可能变化，每次进页都刷新）。</summary>
    private void RefreshVaultSection()
    {
        if (VaultStatusText is null)
        {
            return;
        }

        var vault = _host.Vault;
        var minutes = _host.Settings.VaultLockMinutes;
        VaultLockBox.SelectedIndex = minutes switch
        {
            <= 0 => 5,
            <= 1 => 0,
            <= 5 => 1,
            <= 15 => 2,
            <= 30 => 3,
            <= 60 => 4,
            _ => 5,
        };
        RefreshBrowserIntegrationState();

        if (!vault.Exists)
        {
            SetVaultStatusTile("Amber");
            VaultStatusText.Text = "未创建（打开后按引导设置主密码）";
            VaultOpenButton.Content = "创建密码库";
            VaultHelloButton.IsEnabled = false;
            VaultHelloText.Text = "创建并解锁密码库后可启用";
            return;
        }

        if (vault.IsBlocked)
        {
            // 阻断态（过新/损坏）与"已锁定"必须区分：前者输密码也没用，指路才是正事。
            SetVaultStatusTile("Red");
            VaultStatusText.Text = "密码库不可用（校验失败或版本过新，密码库窗口中有处理指引）";
            VaultOpenButton.Content = "查看处理方式";
            VaultHelloButton.IsEnabled = false;
            VaultHelloText.Text = "请先在密码库窗口中按提示处理这个库文件";
            return;
        }

        if (vault.IsUnlocked)
        {
            SetVaultStatusTile("Green");
            VaultStatusText.Text = $"已解锁 · {vault.Data!.Entries.Count} 个条目";
            VaultOpenButton.Content = "打开密码库";
            VaultHelloButton.IsEnabled = true;
            VaultHelloButton.Content = vault.HasHelloBlob ? "关闭" : "启用";
            VaultHelloText.Text = vault.HasHelloBlob
                ? "已启用：锁定后仍可用指纹 / PIN 快速解锁（修改主密码后需重新启用）"
                : "用指纹/PIN 免输主密码（锁定后也可用）";
        }
        else
        {
            SetVaultStatusTile("Red");
            VaultStatusText.Text = "已锁定";
            VaultOpenButton.Content = "打开密码库";
            // 关闭快速解锁只删 Hello 副本与系统凭据，不需要库密钥 —— 锁定时也放开，
            // 这样「PIN 丢了 / 想立刻收回指纹解锁」不必先解锁。
            VaultHelloButton.IsEnabled = vault.HasHelloBlob;
            VaultHelloButton.Content = vault.HasHelloBlob ? "关闭" : "启用";
            VaultHelloText.Text = vault.HasHelloBlob
                ? "已启用 · 锁定时可用指纹 / PIN 解锁；关闭后只能用主密码"
                : "解锁密码库后即可启用";
        }
    }

    /// <summary>状态釉块按库状态着色：未创建琥珀 / 已锁定红 / 已解锁绿（与语义色板同源）。</summary>
    private void SetVaultStatusTile(string tone)
    {
        VaultStatusTile.Style = (Style)Root.Resources[$"RowTile{tone}Style"];
        VaultStatusIcon.Foreground = (Brush)Root.Resources[$"RowGlyph{tone}Brush"];
    }

    private void OnOpenVault(object sender, RoutedEventArgs e)
    {
        _host.ToggleVault();
        Dismiss();
    }

    private async void OnToggleHello(object sender, RoutedEventArgs e)
    {
        var vault = _host.Vault;
        // 关闭方向不需要库密钥（只是删本地副本与系统凭据），只有启用才必须先解锁。
        var disabling = vault.HasHelloBlob;
        if (!disabling && !vault.IsUnlocked)
        {
            ShowError("请先解锁密码库再启用快速解锁。");
            return;
        }

        VaultHelloButton.IsEnabled = false;
        try
        {
            if (vault.HasHelloBlob)
            {
                await vault.DisableHelloAsync();
                _host.Toast.Show("Windows Hello 快速解锁已关闭");
            }
            else if (!await vault.EnableHelloAsync())
            {
                ShowError("启用快速解锁失败：可能已在系统弹窗中取消。");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            ShowError("快速解锁操作失败：" + ex.Message);
        }
        finally
        {
            RefreshVaultSection();
        }
    }

    private void OnVaultLockChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyAndSave();
    }

    // ---------------- 浏览器自动填充集成 ----------------

    private int _browserProbeGen;

    private async void RefreshBrowserIntegrationState()
    {
        if (VaultBrowserStatus is null)
        {
            return;
        }

        var gen = ++_browserProbeGen;
        var hostEnabled = _host.Settings.VaultBrowserIntegration;
        var (regEnabled, configuredId, extFolder, browsers) = await Task.Run(() => (
            BrowserIntegration.IsEnabled(),
            BrowserIntegration.GetConfiguredExtensionId(),
            BrowserIntegration.FindExtensionFolder(),
            BrowserIntegration.DetectBrowsers()));

        if (gen != _browserProbeGen || VaultBrowserStatus is null)
        {
            return;
        }

        var enabled = regEnabled && hostEnabled;
        _lastConfiguredExtId = configuredId;
        _lastBrowserIntegrationEnabled = enabled;

        // 回填已关联的 ID：输入框没在编辑中时才覆盖，避免打断正在输入的用户。
        if (VaultExtIdBox.FocusState == FocusState.Unfocused && !string.IsNullOrEmpty(configuredId))
        {
            VaultExtIdBox.Text = configuredId;
        }
        else if (VaultExtIdBox.FocusState == FocusState.Unfocused && string.IsNullOrWhiteSpace(VaultExtIdBox.Text))
        {
            // 还没关联时按扩展文件夹路径预计算 ID：用户在浏览器里加载的就是这个文件夹，
            // ID 一致，免去去 chrome://extensions 复制粘贴这一步。
            if (extFolder != null)
            {
                VaultExtIdBox.Text = BrowserIntegration.ComputeUnpackedExtensionId(extFolder);
            }
        }

        VaultBrowserStatus.Text = (enabled, configuredId) switch
        {
            (true, not null) => "已启用 · 已关联扩展 ID",
            (true, null) => "已启用，但尚未关联扩展 ID —— 浏览器扩展将无法连接，填入 ID 后点“启用”重新写入",
            _ => "未启用",
        };
        // 状态驱动显隐：装好之后这页安静下来，引导收起、禁用提到头部；
        // ID 手填这类兜底路径收进默认折叠的「手动配置」。
        VaultBrowserGuide.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        VaultTopDisableButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateVaultEnableButtonState();

        // 浏览器检测行：装了哪个浏览器就显示哪一行。
        VaultChromeRow.Visibility = browsers.Any(b => b.Id == "chrome") ? Visibility.Visible : Visibility.Collapsed;
        VaultEdgeRow.Visibility = browsers.Any(b => b.Id == "edge") ? Visibility.Visible : Visibility.Collapsed;

        // 最近取用（内存审计，只记 host 与结果）：让"扩展刚才在哪些站点取过凭据"可见。
        var audit = _host.VaultBridgeAudit;
        if (enabled && audit.Count > 0)
        {
            VaultAuditText.Visibility = Visibility.Visible;
            VaultAuditText.Text = "最近取用：" + string.Join("；", audit
                .TakeLast(3)
                .Reverse()
                .Select(r => $"{r.AtUtc.ToLocalTime():MM-dd HH:mm} {DescribeAuditRecord(r)}"));
        }
        else
        {
            VaultAuditText.Visibility = Visibility.Collapsed;
        }
    }

    private static string DescribeAuditRecord(VaultAuditRecord record) => record.Result switch
    {
        VaultAuditResult.Ok => record.Count > 0 ? $"{record.Host}（返回 {record.Count} 条）" : record.Host,
        VaultAuditResult.VaultLocked => $"{record.Host}（库已锁定，未返回）",
        VaultAuditResult.RateLimited => "请求过于频繁，已限流",
        VaultAuditResult.IntegrationDisabled => "集成已关闭，已拒绝",
        VaultAuditResult.Blocked => $"{record.Host}（库不可用，已拒绝）",
        VaultAuditResult.NotPaired => $"{record.Host}（未关联，已拒绝）",
        _ => record.Host,
    };

    /// <summary>
    /// 一键安装：写好 NMH 关联（ID 按扩展文件夹路径计算）→ 打开浏览器扩展页 →
    /// 弹出扩展文件夹，用户把文件夹拖进扩展页即完成，全程无需复制 ID。
    /// </summary>
    private async void OnInstallToBrowser(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string browserId })
        {
            return;
        }

        var folder = BrowserIntegration.FindExtensionFolder();
        if (folder == null)
        {
            ShowError("没有找到扩展文件夹（ext/snapflow-vault）。");
            return;
        }

        var id = BrowserIntegration.ComputeUnpackedExtensionId(folder);
        if (!ApplyAndSave(vaultBrowserIntegration: true))
        {
            return;
        }

        var error = BrowserIntegration.Enable(id);
        if (error != null)
        {
            ApplyAndSave(vaultBrowserIntegration: false);
            ShowError(error);
            return;
        }

        RefreshBrowserIntegrationState();

        var target = browserId switch
        {
            "edge" => BrowserIntegration.DetectBrowsers().FirstOrDefault(b => b.Id == "edge"),
            _ => BrowserIntegration.DetectBrowsers().FirstOrDefault(b => b.Id == "chrome"),
        };
        if (target == null)
        {
            ShowError("没有找到这个浏览器，可能未安装。");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target.ExePath, target.ExtensionsUrl)
            {
                UseShellExecute = true,
            });
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{folder}\"");
        }
        catch (Exception ex)
        {
            ShowError("无法启动浏览器：" + ex.Message);
            return;
        }

        await ShowSettingsInfoAsync(
            "最后一步：把文件夹拖进扩展页",
            "① 浏览器已打开扩展管理页，资源管理器已弹出并选中 snapflow-vault 文件夹\n"
            + "② 如果提示需要「开发者模式」，点允许即可\n"
            + "③ 把这个文件夹拖进扩展页，安装就完成了\n\n"
            + "装好后从浏览器工具栏的 SnapFlow 图标取用密码：当前站点一键填充、生成强密码；首次连接时桌面端会弹确认。");
    }

    private ContentDialog? _activeDialog;

    /// <summary>设置页内的提示对话框（与 PasswordWindow 的 ShowAppConfirmAsync 同观感）。</summary>
    private async Task ShowSettingsInfoAsync(string title, string message)
    {
        if (_activeDialog != null || Content.XamlRoot == null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                LineHeight = 20,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            },
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        dialog.Glassify();
        _activeDialog = dialog;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            if (ReferenceEquals(_activeDialog, dialog))
            {
                _activeDialog = null;
            }
        }
    }

    /// <summary>手动配置面板的展开/收起（原来由 Expander 承担，现在自己管）。</summary>
    private void OnToggleVaultAdvanced(object sender, RoutedEventArgs e)
    {
        try
        {
            var show = VaultAdvancedPanel.Visibility != Visibility.Visible;
            VaultAdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            VaultAdvancedChevron.Glyph = show ? "\uE70E" : "\uE70D";
        }
        catch (Exception ex)
        {
            Log.Error($"切换手动配置面板失败：{ex.Message}");
        }
    }

    /// <summary>按扩展文件夹路径算出 ID 并填入，替代手工复制。</summary>
    private void OnVaultDetectExtensionId(object sender, RoutedEventArgs e)
    {
        var folder = BrowserIntegration.FindExtensionFolder();
        if (folder == null)
        {
            ShowError("没有找到扩展文件夹（ext/snapflow-vault）。如果你把扩展复制到了别处加载，请仍从 chrome://extensions 复制 ID 粘进来。");
            return;
        }

        VaultExtIdBox.Text = BrowserIntegration.ComputeUnpackedExtensionId(folder);
        RefreshBrowserIntegrationState();
        _host.Toast.Show("已按扩展文件夹路径算出 ID 并填入");
    }

    /// <summary>在资源管理器中打开扩展文件夹，省去在仓库里翻找。</summary>
    private void OnVaultOpenExtensionFolder(object sender, RoutedEventArgs e)
    {
        var folder = BrowserIntegration.FindExtensionFolder();
        if (folder == null)
        {
            ShowError("没有找到扩展文件夹（ext/snapflow-vault）。");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", folder)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            ShowError("无法打开扩展文件夹：" + ex.Message);
        }
    }

    private void OnVaultExtIdChanged(object sender, TextChangedEventArgs e) => UpdateVaultEnableButtonState();

    private void UpdateVaultEnableButtonState()
    {
        if (VaultBrowserEnableButton is null || VaultExtIdBox is null)
        {
            return;
        }

        VaultBrowserEnableButton.IsEnabled = !_lastBrowserIntegrationEnabled
            || (!string.IsNullOrWhiteSpace(VaultExtIdBox.Text)
                && !string.Equals(VaultExtIdBox.Text.Trim(), _lastConfiguredExtId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>兼容粘贴完整 chrome-extension:// 链接或带空白的 ID。</summary>
    private static string NormalizeExtensionId(string input)
    {
        var id = input.Trim();
        const string prefix = "chrome-extension://";
        if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            id = id[prefix.Length..];
        }

        return id.TrimEnd('/').Trim();
    }

    private void OnVaultBrowserEnable(object sender, RoutedEventArgs e)
    {
        var extensionId = NormalizeExtensionId(VaultExtIdBox.Text);

        // Chromium 扩展 ID 是 32 个小写字母 a–p；空或格式不对都直接拦下，避免悄悄写入连不上的清单。
        if (extensionId.Length == 0)
        {
            ShowError("请先在 chrome://extensions 复制扩展 ID 并填入。");
            return;
        }

        if (extensionId.Length != 32 || !extensionId.All(c => c is >= 'a' and <= 'p'))
        {
            ShowError("扩展 ID 格式不正确：应为 32 位小写字母（a–p），可在 chrome://extensions 的扩展详情中复制。");
            return;
        }

        var error = BrowserIntegration.Enable(extensionId);
        if (error != null)
        {
            ShowError(error);
            return;
        }

        VaultExtIdBox.Text = extensionId;
        ApplyAndSave(vaultBrowserIntegration: true);
        RefreshBrowserIntegrationState();
        _host.Toast.Show("浏览器集成已启用（扩展首次连接时会请求确认）");
    }

    private void OnVaultBrowserDisable(object sender, RoutedEventArgs e)
    {
        BrowserIntegration.Disable();
        ApplyAndSave(vaultBrowserIntegration: false);
        RefreshBrowserIntegrationState();
        _host.Toast.Show("浏览器集成已禁用");
    }
}
