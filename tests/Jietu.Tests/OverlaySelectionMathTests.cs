namespace Jietu.Tests;

public sealed class OverlaySelectionMathTests
{
    [Fact]
    public void FormatColorCode_FormatsHexAndRgb()
    {
        Assert.Equal("#2D6EFA", OverlaySelectionMath.FormatColorCode(0x2D, 0x6E, 0xFA, rgbFormat: false));
        Assert.Equal("rgb(45, 110, 250)", OverlaySelectionMath.FormatColorCode(45, 110, 250, rgbFormat: true));
    }

    [Fact]
    public void ClampNudge_KeepsSelectionInsideMonitorBounds()
    {
        var topLeft = OverlaySelectionMath.ClampNudge(2, 3, 100, 80, -10, -10, 1920, 1080);
        Assert.Equal((0d, 0d), topLeft);

        var bottomRight = OverlaySelectionMath.ClampNudge(1815, 995, 100, 80, 20, 20, 1920, 1080);
        Assert.Equal((1820d, 1000d), bottomRight);

        var inside = OverlaySelectionMath.ClampNudge(100, 200, 100, 80, 10, -5, 1920, 1080);
        Assert.Equal((110d, 195d), inside);
    }
}
