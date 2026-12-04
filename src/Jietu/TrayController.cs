namespace Jietu;

/// <summary>
/// 托盘交互流：左键/右键统一入口菜单（有穿透贴图时左键优先一键恢复）。
/// 菜单结构完全由 TrayMenuModel 驱动，避免入口分裂。
/// </summary>
internal sealed class TrayController
{
    private readonly Func<HistoryWindow> _ensureHistory;
    private readonly PinManager _pins;
    private readonly TrayIcon _tray;
    private readonly CaptureOrchestrator _capture;
    private readonly SettingsApplier _settingsApplier;
    private readonly Func<AppSettings> _settings;
    private readonly Action<Task> _track;
    private readonly Func<SettingsWindow> _openSettings;
    private readonly Action _shutdown;
    private readonly IToastSink _toast;
    private readonly Func<bool> _vaultUnlocked;
    private readonly Action _showVault;
    private readonly Action _lockVault;
    private readonly Action _showMarkdown;
    private long _lastTrayClick;

    public TrayController(
        Func<HistoryWindow> ensureHistory,
        PinManager pins,
        TrayIcon tray,
        CaptureOrchestrator capture,
        SettingsApplier settingsApplier,
        Func<AppSettings> settings,
        Action<Task> track,
        Func<SettingsWindow> openSettings,
        Action shutdown,
        IToastSink toast,
        Func<bool> vaultUnlocked,
        Action showVault,
        Action lockVault,
        Action showMarkdown)
    {
        _ensureHistory = ensureHistory;
        _pins = pins;
        _tray = tray;
        _capture = capture;
        _settingsApplier = settingsApplier;
        _settings = settings;
        _track = track;
        _openSettings = openSettings;
        _shutdown = shutdown;
        _toast = toast;
        _vaultUnlocked = vaultUnlocked;
        _showVault = showVault;
        _lockVault = lockVault;
        _showMarkdown = showMarkdown;
    }

    public void Handle(uint message, PasteTarget foreground)
    {
        var isLeftClick = message is NativeMethods.WmLButtonUp or NativeMethods.WmLButtonDblClk or NativeMethods.NinSelect;
        var isRightClick = message is NativeMethods.WmRButtonUp or NativeMethods.WmContextMenu;
        if (!isLeftClick && !isRightClick)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastTrayClick < 250)
        {
            return;
        }
        _lastTrayClick = now;

        if (isLeftClick && _pins.AnyGhost)
        {
            _pins.RestoreGhosts();
            _toast.Show("已恢复贴图鼠标交互");
            return;
        }

        ShowAndDispatchMenu(foreground);
    }

    private void ShowAndDispatchMenu(PasteTarget foreground)
    {
        var settings = _settings();
        var ctx = new TrayMenuContext(
            settings.Paused,
            settings.RunAtStartup,
            settings.RegionHotkey,
            settings.HistoryHotkey,
            _pins.Count,
            _pins.AnyGhost,
            settings.ShowOsd,
            settings.OsdDisplay,
            settings.VaultHotkey,
            _vaultUnlocked(),
            settings.MarkdownHotkey);

        switch (_tray.ShowMenu(ctx))
        {
            case TrayCommand.CaptureNow:
                _track(_capture.CaptureAsync(foreground, 0));
                break;
            case TrayCommand.CaptureDelay3:
                _track(_capture.CaptureAsync(foreground, 3));
                break;
            case TrayCommand.CaptureDelay5:
                _track(_capture.CaptureAsync(foreground, 5));
                break;
            case TrayCommand.CaptureDelay10:
                _track(_capture.CaptureAsync(foreground, 10));
                break;
            case TrayCommand.ShowHistory:
                _ensureHistory().Present(foreground);
                break;
            case TrayCommand.ShowVault:
                _showVault();
                break;
            case TrayCommand.ShowMarkdown:
                _showMarkdown();
                break;
            case TrayCommand.LockVault:
                _lockVault();
                break;
            case TrayCommand.ClosePins:
                _pins.CloseAll();
                break;
            case TrayCommand.RestoreGhostPins:
                _pins.RestoreGhosts();
                _toast.Show("已恢复贴图鼠标交互");
                break;
            case TrayCommand.ToggleOsd:
                _settingsApplier.ToggleOsd();
                break;
            case TrayCommand.OsdDisplayPrimary:
                _settingsApplier.SetOsdDisplay("Primary");
                break;
            case TrayCommand.OsdDisplayFollowCursor:
                _settingsApplier.SetOsdDisplay("FollowCursor");
                break;
            case TrayCommand.TogglePause:
                _settingsApplier.SetPaused(!settings.Paused);
                break;
            case TrayCommand.ShowSettings:
                _openSettings().Show(null);
                break;
            case TrayCommand.Exit:
                _shutdown();
                break;
        }
    }
}
