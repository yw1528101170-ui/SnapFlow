using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Jietu;

/// <summary>SettingsWindow 的「热键录制与键帽渲染」部分（partial）。</summary>
public sealed partial class SettingsWindow
{
    private void OnRegionHotkeyClick(object sender, RoutedEventArgs e)
    {
        StartRecording(RegionHotkeyBtn, RegionKeycapsHost);
    }

    private void OnHistoryHotkeyClick(object sender, RoutedEventArgs e)
    {
        StartRecording(HistoryHotkeyBtn, HistoryKeycapsHost);
    }

    private void OnVaultHotkeyClick(object sender, RoutedEventArgs e)
    {
        StartRecording(VaultHotkeyBtn, VaultKeycapsHost);
    }

    private void OnMarkdownHotkeyClick(object sender, RoutedEventArgs e)
    {
        StartRecording(MarkdownHotkeyBtn, MarkdownKeycapsHost);
    }

    private void StartRecording(Button btn, StackPanel host)
    {
        EndRecording();
        _recordingButton = btn;
        // 模板里的自定义录制态：品牌色描边 + 呼吸光晕；其余按钮进入禁用态避免同时录制。
        VisualStateManager.GoToState(btn, "Recording", true);
        foreach (var other in HotkeyButtons)
        {
            other.IsEnabled = other != btn;
        }
        host.Children.Clear();
        var recordingText = new TextBlock
        {
            Text = "按下新快捷键，Esc 取消",
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["SnapFlowAccentBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        host.Children.Add(recordingText);
    }

    private void EndRecording()
    {
        foreach (var button in HotkeyButtons)
        {
            button.IsEnabled = true;
        }
        if (_recordingButton == null)
        {
            return;
        }

        // RecordingStates 组没有 Normal 态，用模板里约定的空 Idle 态把录制态带回去。
        VisualStateManager.GoToState(_recordingButton, "Idle", true);
        _recordingButton = null;
    }

    /// <summary>四颗可录制的热键按钮（截图 / 历史 / 密码库 / Markdown）：录制期间互斥禁用，结束整组恢复。</summary>
    private Button[] HotkeyButtons => [RegionHotkeyBtn, HistoryHotkeyBtn, VaultHotkeyBtn, MarkdownHotkeyBtn];

    private void OnHotkeyLostFocus(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _recordingButton))
        {
            EndRecording();
            RenderHotkeyKeycaps();
            ShowError(null);
        }
    }

    private void OnHotkeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recordingButton == null)
        {
            return;
        }

        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            // 取消录制
            EndRecording();
            RenderHotkeyKeycaps();
            ShowError(null);
            return;
        }

        if (IsModifier(e.Key))
        {
            return;
        }

        var mods = CurrentModifiers();
        if ((mods & (HotkeyGesture.ModAlt | HotkeyGesture.ModControl | HotkeyGesture.ModWin)) == 0)
        {
            ShowError("快捷键请至少包含 Alt、Ctrl 或 Win。");
            return;
        }

        var formatted = HotkeyGesture.Format(mods, (uint)e.Key);
        // 录制结果必须能被 TryParse 解析，否则写进配置会让整页保存永久失败。
        if (!HotkeyGesture.TryParse(formatted, out _, out var hotkeyError))
        {
            EndRecording();
            RenderHotkeyKeycaps();
            ShowError(string.IsNullOrWhiteSpace(hotkeyError) ? $"不支持把 {formatted} 设为快捷键。" : hotkeyError);
            return;
        }

        if (_recordingButton == RegionHotkeyBtn)
        {
            _regionHotkey = formatted;
        }
        else if (_recordingButton == HistoryHotkeyBtn)
        {
            _historyHotkey = formatted;
        }
        else if (_recordingButton == VaultHotkeyBtn)
        {
            _vaultHotkey = formatted;
        }
        else if (_recordingButton == MarkdownHotkeyBtn)
        {
            _markdownHotkey = formatted;
        }

        EndRecording();
        RenderHotkeyKeycaps();
        ApplyAndSave();
    }

    private void OnResetHotkeysClick(object sender, RoutedEventArgs e)
    {
        EndRecording();
        _regionHotkey = AppSettings.DefaultRegionHotkey;
        _historyHotkey = AppSettings.DefaultHistoryHotkey;
        _vaultHotkey = AppSettings.DefaultVaultHotkey;
        _markdownHotkey = AppSettings.DefaultMarkdownHotkey;
        RenderHotkeyKeycaps();
        ApplyAndSave();
    }

    /// <summary>四个热键的键帽整组重绘：任一改动都要整组一起刷，避免只更新录到的那一行。</summary>
    private void RenderHotkeyKeycaps()
    {
        RenderKeycaps(RegionKeycapsHost, _regionHotkey);
        RenderKeycaps(HistoryKeycapsHost, _historyHotkey);
        RenderKeycaps(VaultKeycapsHost, _vaultHotkey);
        RenderKeycaps(MarkdownKeycapsHost, _markdownHotkey);
    }

    private void RenderKeycaps(StackPanel host, string hotkey)
    {
        host.Children.Clear();
        if (string.IsNullOrWhiteSpace(hotkey))
        {
            host.Children.Add(new TextBlock { Text = "未设置", FontSize = 12, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            UpdateResetHotkeysState();
            return;
        }

        var parts = hotkey.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                host.Children.Add(new TextBlock
                {
                    Text = "+",
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 1, 0),
                });
            }

            var keyBorder = new Border
            {
                Style = (Style)Application.Current.Resources["HotkeyKeycapStyle"],
                Child = new TextBlock
                {
                    Text = parts[i],
                    FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            host.Children.Add(keyBorder);
        }

        UpdateResetHotkeysState();
    }

    /// <summary>已是默认热键时禁用「恢复默认」，避免一个无效按钮悬在组头。</summary>
    private void UpdateResetHotkeysState()
    {
        var changed = !string.Equals(_regionHotkey, AppSettings.DefaultRegionHotkey, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(_historyHotkey, AppSettings.DefaultHistoryHotkey, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(_vaultHotkey, AppSettings.DefaultVaultHotkey, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(_markdownHotkey, AppSettings.DefaultMarkdownHotkey, StringComparison.OrdinalIgnoreCase);
        ResetHotkeysButton.IsEnabled = changed;
    }

    private static bool IsModifier(VirtualKey key)
    {
        return key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
            or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
            or VirtualKey.LeftWindows or VirtualKey.RightWindows;
    }

    private static uint CurrentModifiers()
    {
        uint mods = 0;
        if (Down(VirtualKey.Control) || Down(VirtualKey.LeftControl) || Down(VirtualKey.RightControl))
        {
            mods |= HotkeyGesture.ModControl;
        }

        if (Down(VirtualKey.Menu) || Down(VirtualKey.LeftMenu) || Down(VirtualKey.RightMenu))
        {
            mods |= HotkeyGesture.ModAlt;
        }

        if (Down(VirtualKey.Shift) || Down(VirtualKey.LeftShift) || Down(VirtualKey.RightShift))
        {
            mods |= HotkeyGesture.ModShift;
        }

        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows))
        {
            mods |= HotkeyGesture.ModWin;
        }

        return mods;
    }

    private static bool Down(VirtualKey key)
    {
        return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }
}
