using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Jietu;

public sealed partial class SettingsWindow
{
    private void OnOpenAppDir(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppContext.BaseDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Info("打开应用目录失败：" + ex.Message);
        }
    }

    /// <summary>打开随包分发的第三方组件与数据来源声明（exe 同目录的 third-party-notices.md）。</summary>
    private async void OnOpenThirdPartyNotices(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "third-party-notices.md");
        try
        {
            if (!File.Exists(path))
            {
                await ShowSettingsInfoAsync("第三方声明",
                    "未找到 third-party-notices.md。\n该文件随安装包分发，位于 SnapFlow 安装目录；也可在源码仓库的 docs/ 目录查看。");
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Info("打开第三方声明失败：" + ex.Message);
        }
    }

    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = "正在查询 GitHub Releases…";
        UpdateStatusText.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        try
        {
            var result = await AppDiagnostics.CheckLatestReleaseAsync();
            if (result.HasUpdate)
            {
                UpdateStatusText.Text = $"发现新版本 {result.LatestTag}（当前 v{AppDiagnostics.CurrentVersion().ToString(3)}）";
                UpdateStatusText.Foreground = (Brush)Application.Current.Resources["SnapFlowAccentBrush"];
                OpenReleaseButton.Tag = result.ReleaseUrl;
                OpenReleaseButton.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = $"已是最新版本（v{AppDiagnostics.CurrentVersion().ToString(3)}，最新 {result.LatestTag}）";
                UpdateStatusText.Foreground = (Brush)Application.Current.Resources["SnapFlowSuccessBrush"];
                OpenReleaseButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            Log.Info("检查更新失败：" + ex.Message);
            UpdateStatusText.Text = "检查失败：" + ex.Message;
            UpdateStatusText.Foreground = (Brush)Application.Current.Resources["SnapFlowDangerBrush"];
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void OnOpenReleasePage(object sender, RoutedEventArgs e)
    {
        var url = OpenReleaseButton.Tag as string ?? AppDiagnostics.ReleasesPageUrl;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Info("打开发布页失败：" + ex.Message);
        }
    }

    private async void OnExportDiagnostics(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker();
        picker.FileTypeChoices.Add("诊断信息压缩包", new List<string> { ".zip" });
        picker.SuggestedFileName = $"SnapFlow-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}";
        picker.SuggestedStartLocation = PickerLocationId.Desktop;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        ExportDiagButton.IsEnabled = false;
        try
        {
            await AppDiagnostics.ExportBundleAsync(file.Path, _host.Settings);
            await ShowSettingsInfoAsync("诊断包已导出",
                $"已保存至：\n{file.Path}\n\n设置敏感字段已脱敏，且不包含密码库主密码或条目凭据，可放心用于问题排查。");
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            await ShowSettingsInfoAsync("导出失败", "无法写入诊断包：" + ex.Message);
        }
        finally
        {
            ExportDiagButton.IsEnabled = true;
        }
    }
}
