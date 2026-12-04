namespace Jietu;

internal enum TrayCommand : uint
{
    None = 0,
    CaptureNow = 1,
    CaptureDelay3 = 13,
    CaptureDelay5 = 14,
    CaptureDelay10 = 15,
    ShowHistory = 20,
    ShowVault = 22,
    LockVault = 23,
    ShowMarkdown = 24,
    ClosePins = 31,
    RestoreGhostPins = 32,
    ToggleOsd = 35,
    OsdDisplayPrimary = 38,
    OsdDisplayFollowCursor = 39,
    TogglePause = 40,
    ShowSettings = 42,
    Exit = 51,
}

internal readonly record struct TrayMenuContext(
    bool Paused,
    bool RunAtStartup,
    string RegionHotkey,
    string HistoryHotkey,
    int PinCount,
    bool HasGhostPins,
    bool ShowOsd,
    string OsdDisplay,
    string VaultHotkey,
    bool VaultUnlocked,
    string MarkdownHotkey);

internal sealed class TrayIcon : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly IntPtr _icon;
    private bool _added;
    // 最近一次 UpdateTip 记录的暂停状态，ReAdd 时用它恢复对应的提示文案。
    private bool _paused;

    public TrayIcon(IntPtr hwnd, bool paused = false)
    {
        _hwnd = hwnd;
        _paused = paused;
        _icon = AppIcon.LoadTray();
        if (_icon == IntPtr.Zero)
        {
            _icon = CreateFallback();
        }
        _added = AddWithRetry();
        if (!_added)
        {
            Log.Error("托盘图标添加失败，错误 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
        else
        {
            Log.Info("托盘图标已就绪");
        }
    }

    /// <summary>
    /// Explorer 崩溃/重启后重新添加托盘图标（必须在 UI 线程调用）。
    /// 任务栏重建时系统不给具体图标发通知，只能先 NimDelete 再重新 NimAdd。
    /// </summary>
    public void ReAdd()
    {
        if (_added)
        {
            var stale = CreateData(_paused);
            NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref stale);
            _added = false;
        }

        _added = AddWithRetry();
        if (_added)
        {
            Log.Info("托盘图标已重新添加");
        }
        else
        {
            Log.Error("托盘图标重新添加失败，错误 " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
    }

    public void UpdateTip(bool paused)
    {
        _paused = paused;
        if (!_added)
        {
            return;
        }

        var data = new NativeMethods.NotifyIconData
        {
            CbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            HWnd = _hwnd,
            UId = 1,
            UFlags = NativeMethods.NifTip,
            SzTip = paused ? "SnapFlow 瞬流 (已暂停记录)" : "SnapFlow 瞬流",
        };
        NativeMethods.Shell_NotifyIcon(NativeMethods.NimModify, ref data);
    }

    /// <summary>
    /// 托盘右键菜单。默认走自绘的玻璃浮层；浮层建不起来（极端环境）时退回系统菜单，
    /// 保证这个入口永远可用。返回 None 表示用户点走/按 Esc，调用方什么都不用做。
    /// </summary>
    public TrayCommand ShowMenu(in TrayMenuContext ctx)
    {
        try
        {
            var rows = TrayMenuModel.Build(ctx);
            var result = TrayMenuWindow.Show(rows, _hwnd);
            if (result.HasValue)
            {
                return result.Value;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        return ShowNativeMenu(ctx);
    }

    private TrayCommand ShowNativeMenu(in TrayMenuContext ctx)
    {
        var menu = NativeMethods.CreatePopupMenu();
        var unattached = new List<IntPtr>();
        try
        {
            var rows = TrayMenuModel.Build(ctx);
            foreach (var row in rows)
            {
                switch (row.Kind)
                {
                    case TrayRowKind.Divider:
                        NativeMethods.AppendMenu(menu, NativeMethods.MfSeparator, 0, null);
                        break;
                    case TrayRowKind.Header:
                        Add(menu, 0, row.Label, disabled: true);
                        break;
                    case TrayRowKind.Toggle:
                        Add(menu, (nuint)row.Command, row.Label, check: row.ToggleOn, disabled: !row.Enabled);
                        break;
                    case TrayRowKind.Chips:
                    {
                        var sub = NativeMethods.CreatePopupMenu();
                        if (sub != IntPtr.Zero)
                        {
                            unattached.Add(sub);
                            foreach (var chip in row.Chips)
                            {
                                Add(sub, (nuint)chip.Command, chip.Label, check: chip.Selected);
                            }

                            NativeMethods.AppendMenu(menu, NativeMethods.MfPopup, (nuint)sub, row.Label);
                            unattached.Remove(sub);
                        }
                        break;
                    }
                    default:
                    {
                        var text = string.IsNullOrWhiteSpace(row.Hint)
                            ? row.Label
                            : $"{row.Label}\t{row.Hint}";
                        Add(menu, (nuint)row.Command, text, disabled: !row.Enabled);
                        if (row.Primary)
                        {
                            NativeMethods.SetMenuDefaultItem(menu, (uint)row.Command, 0);
                        }
                        break;
                    }
                }
            }

            NativeMethods.GetCursorPos(out var point);
            NativeMethods.SetForegroundWindow(_hwnd);
            var command = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TpmReturnCmd | NativeMethods.TpmRightButton | NativeMethods.TpmNoNotify,
                point.X,
                point.Y,
                0,
                _hwnd,
                IntPtr.Zero);
            NativeMethods.PostMessage(_hwnd, NativeMethods.WmNull, IntPtr.Zero, IntPtr.Zero);
            return (TrayCommand)command;
        }
        finally
        {
            foreach (var sub in unattached)
            {
                NativeMethods.DestroyMenu(sub);
            }
            NativeMethods.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        TrayMenuWindow.DisposeActive();
        if (_added)
        {
            var data = CreateData();
            NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_icon);
        }
    }

    private NativeMethods.NotifyIconData CreateData(bool paused = false)
    {
        return new NativeMethods.NotifyIconData
        {
            CbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            HWnd = _hwnd,
            UId = 1,
            UFlags = NativeMethods.NifMessage | NativeMethods.NifIcon | NativeMethods.NifTip,
            UCallbackMessage = NativeMethods.TrayCallback,
            HIcon = _icon,
            SzTip = paused ? "SnapFlow 瞬流 (已暂停记录)" : "SnapFlow 瞬流",
        };
    }

    // 沿用构造期逻辑：最多 5 轮，失败时 NimDelete 后重试一次（Explorer 重启后首批 NimAdd 常失败）。
    private bool AddWithRetry()
    {
        var data = CreateData(_paused);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref data))
            {
                return true;
            }

            NativeMethods.Shell_NotifyIcon(NativeMethods.NimDelete, ref data);
            Thread.Sleep(60);
            if (NativeMethods.Shell_NotifyIcon(NativeMethods.NimAdd, ref data))
            {
                return true;
            }
        }

        return false;
    }

    private static void Add(IntPtr menu, nuint id, string text, bool check = false, bool disabled = false)
    {
        var flags = NativeMethods.MfString;
        if (check)
        {
            flags |= NativeMethods.MfChecked;
        }
        if (disabled)
        {
            flags |= NativeMethods.MfDisabled | NativeMethods.MfGrayed;
        }

        NativeMethods.AppendMenu(menu, flags, id, text);
    }

    private static IntPtr CreateFallback()
    {
        const int size = 32;
        var info = new NativeMethods.BitmapInfo
        {
            Header = new NativeMethods.BitmapInfoHeader
            {
                BiSize = 40,
                BiWidth = size,
                BiHeight = -size,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = NativeMethods.BiRgb,
            },
        };
        var screen = NativeMethods.GetDC(IntPtr.Zero);
        var color = NativeMethods.CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);
        NativeMethods.ReleaseDC(IntPtr.Zero, screen);
        if (color == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (color != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(color);
            }

            return IntPtr.Zero;
        }
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                var dx = Math.Abs(x - 15.5) / 14.0;
                var dy = Math.Abs(y - 15.5) / 14.0;
                var dist = Math.Pow(dx * dx * dx * dx + dy * dy * dy * dy, 0.25);
                if (dist > 1.0)
                {
                    pixels[i + 3] = 0;
                    continue;
                }

                var t = (x + y) / 62.0;
                pixels[i] = (byte)(74 + (115 - 74) * (1 - t));
                pixels[i + 1] = (byte)(160 + (220 - 160) * (1 - t));
                pixels[i + 2] = 0;
                pixels[i + 3] = 255;

                var rx = Math.Abs(x - 15.5);
                var ry = Math.Abs(y - 15.5);
                var inArm = (rx >= 4.5 && rx <= 8.5 && ry >= 6.5 && ry <= 8.5) ||
                             (ry >= 4.5 && ry <= 8.5 && rx >= 6.5 && rx <= 8.5);
                var inDot = rx <= 1.5 && ry <= 1.5;

                if (inArm || inDot)
                {
                    pixels[i] = 255;
                    pixels[i + 1] = 255;
                    pixels[i + 2] = 255;
                }
            }
        }

        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bits, pixels.Length);
        var mask = NativeMethods.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        var iconInfo = new NativeMethods.IconInfo
        {
            FIcon = true,
            HbmColor = color,
            HbmMask = mask,
        };
        var icon = NativeMethods.CreateIconIndirect(ref iconInfo);
        NativeMethods.DeleteObject(color);
        NativeMethods.DeleteObject(mask);
        return icon;
    }
}
