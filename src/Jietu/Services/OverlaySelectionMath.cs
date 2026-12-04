namespace Jietu;

/// <summary>
/// 截图遮罩的纯几何与取色计算：脱离 WinUI Window 独立存在，方便单元测试覆盖选区边界与色值格式化。
/// </summary>
public static class OverlaySelectionMath
{
    public static string FormatColorCode(byte r, byte g, byte b, bool rgbFormat)
        => rgbFormat ? $"rgb({r}, {g}, {b})" : $"#{r:X2}{g:X2}{b:X2}";

    public static (double X, double Y) ClampNudge(
        double x,
        double y,
        double width,
        double height,
        int dx,
        int dy,
        double boundsWidth,
        double boundsHeight)
    {
        var maxX = Math.Max(0, boundsWidth - width);
        var maxY = Math.Max(0, boundsHeight - height);
        return (Math.Clamp(x + dx, 0, maxX), Math.Clamp(y + dy, 0, maxY));
    }
}
