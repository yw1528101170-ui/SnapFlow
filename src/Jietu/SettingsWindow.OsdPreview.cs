using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Jietu;

/// <summary>SettingsWindow 的「OSD 仿真预览与显示器定位设置」部分（partial）。</summary>
public sealed partial class SettingsWindow
{
    private void UpdateOsdPreviewPosition()
    {
        if (OsdPreviewHost == null)
        {
            return;
        }

        // 缺口形卡片两侧留白对称，摆在预览区正中
        OsdPreviewHost.HorizontalAlignment = HorizontalAlignment.Center;
        OsdPreviewHost.Margin = new Thickness(16, 0, 16, 0);
        _osdPreviewSignature = string.Empty;
        RefreshOsdPreview();
    }

    /// <summary>预览只在 OSD 面板可见时按秒刷新，离开面板即停表，不做无意义重绘。</summary>
    private void StartOsdPreview()
    {
        RefreshOsdPreview();
        _osdPreviewTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _osdPreviewTimer.Tick -= OnOsdPreviewTick;
        _osdPreviewTimer.Tick += OnOsdPreviewTick;
        _osdPreviewTimer.Start();
    }

    private void StopOsdPreview() => _osdPreviewTimer?.Stop();

    private void OnOsdPreviewTick(object? sender, object e) => RefreshOsdPreview();

    /// <summary>
    /// 用桌面悬浮窗真正在用的渲染器出图：先按预览区宽度反推合适缩放，
    /// 再渲染稳定态位图并解码给 Image。数值签名不变时直接跳过，避免每秒空转。
    /// </summary>
    private async void RefreshOsdPreview()
    {
        if (_osdPreviewRendering || OsdPreviewStage == null || OsdPreviewImage == null)
        {
            return;
        }

        double availableDip = OsdPreviewStage.ActualWidth - OsdPreviewHost.Margin.Left - OsdPreviewHost.Margin.Right;
        if (availableDip < 80 || OsdPreviewStage.XamlRoot is not { } root)
        {
            return;
        }

        var metrics = _host.CurrentMetrics is { } live ? OsdRenderer.Metrics.From(live) : OsdPreviewRenderer.Demo;
        double raster = root.RasterizationScale > 0 ? root.RasterizationScale : 1.0;

        float natural = OsdPreviewRenderer.NaturalWidth(metrics);
        if (natural <= 1f)
        {
            return;
        }

        // 预览最多按 1:1 呈现（再放大就不是「实际大小」了）
        float scale = Math.Clamp((float)(availableDip * raster / natural), 0.35f, 1f);
        string signature = string.Create(CultureInfo.InvariantCulture,
            $"{metrics.Gpu:0}|{metrics.Cpu:0}|{metrics.Ram:0}|{metrics.Temp:0}|{metrics.VramGb:0.0}|" +
            $"{metrics.Ghz:0.00}|{metrics.Down:0}|{metrics.Up:0}|{metrics.Fps:0}|{metrics.FpsMeasured}|{scale:0.000}");
        if (string.Equals(signature, _osdPreviewSignature, StringComparison.Ordinal))
        {
            return;
        }

        _osdPreviewRendering = true;
        try
        {
            var metricsSnapshot = metrics;
            var bitmap = await Task.Run(() => OsdPreviewRenderer.Render(scale, metricsSnapshot));
            if (bitmap is not { } bmp)
            {
                return;
            }

            OsdPreviewImage.Source = await ImageBytes.PngToBitmapAsync(bmp.Png);
            OsdPreviewImage.Width = bmp.Width / raster;
            OsdPreviewImage.Height = bmp.Height / raster;

            // 舞台高度跟着图片走（含阴影留白），不留下与内容无关的大片空黑
            double stageHeight = Math.Round(bmp.Height / raster) + 4;
            if (Math.Abs(OsdPreviewStage.Height - stageHeight) > 0.5)
            {
                OsdPreviewStage.Height = stageHeight;
            }

            _osdPreviewSignature = signature;

            OsdPreviewHint.Text = "常态为紧凑态，鼠标悬停才展开为详细版；"
                + (_host.CurrentMetrics is null
                    ? "当前未开启屏幕性能悬浮窗，预览使用示例数据"
                    : metrics.FpsMeasured
                        ? "预览由桌面悬浮窗的真实渲染器生成，数值与实机同步"
                        : string.Create(CultureInfo.InvariantCulture,
                            $"预览由桌面悬浮窗的真实渲染器生成；当前环境读不到合成器帧计数，帧率格显示刷新率 {metrics.RefreshHz:0}Hz"));
        }
        catch (Exception ex)
        {
            Log.Info("OSD preview failed: " + ex.Message);
        }
        finally
        {
            _osdPreviewRendering = false;
        }
    }

    private void OnOsdDisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            ApplyAndSave();
        }
    }

    private void OnMultiMonitorModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            ApplyAndSave();
        }
    }
}
