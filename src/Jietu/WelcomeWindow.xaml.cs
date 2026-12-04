using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;

namespace Jietu;

public sealed partial class WelcomeWindow : Window
{
    private readonly AppHost _host;
    private bool _loading = true;
    private bool _allowClose;

    public WelcomeWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();
        WindowChrome.Apply(this, TitleBar, Root);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        AppWindow.Closing += (_, e) =>
        {
            if (_allowClose)
            {
                return;
            }

            e.Cancel = true;
            Dismiss();
        };

        SyncFromSettings();
    }

    public void AllowClose() => _allowClose = true;

    public void Present()
    {
        SyncFromSettings();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.MoveAndResize(ScreenUtil.PlaceNearCursor(hwnd, 480, 470));
        Motion.WindowIn(Root);
        Activate();
    }

    private void SyncFromSettings()
    {
        _loading = true;
        try
        {
            var s = _host.Settings;
            RegionKeyText.Text = FormatKey(s.RegionHotkey);
            HistoryKeyText.Text = FormatKey(s.HistoryHotkey);
            ExtraKeysText.Text = $"{FormatKey(s.VaultHotkey)} / {s.MarkdownHotkey.Split('+').LastOrDefault() ?? "M"}";
            StartupSwitch.IsOn = s.RunAtStartup;
        }
        finally
        {
            _loading = false;
        }
    }

    private static string FormatKey(string hotkey)
        => string.IsNullOrWhiteSpace(hotkey) ? "未设置" : hotkey.Replace("+", " + ");

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        _host.SetRunAtStartup(StartupSwitch.IsOn);
    }

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        _host.MarkFirstRunCompleted();
        Dismiss();
        _host.Toast.Show($"SnapFlow 已在右下角托盘待命（按 {_host.Settings.RegionHotkey} 截图）");
    }

    private void OnTryCaptureClick(object sender, RoutedEventArgs e)
    {
        _host.MarkFirstRunCompleted();
        Dismiss();
        _host.StartCaptureNow();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            OnDoneClick(this, new RoutedEventArgs());
        }
    }

    private void Dismiss()
    {
        _host.MarkFirstRunCompleted();
        AppWindow.Hide();
    }
}
