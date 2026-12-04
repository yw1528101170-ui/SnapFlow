namespace Jietu.Tests;

public sealed class RenderingRegressionTests
{
    [Fact]
    public void AnnotationRenderer_Render_ZeroDimensions_DoesNotThrow()
    {
        var strokes = new[]
        {
            new AnnotateStroke
            {
                Kind = AnnotateKind.Ellipse,
                B = 0,
                G = 0,
                R = 255,
                Points = [(0, 0), (10, 10)],
                WidthPx = 4,
            },
        };

        var result = AnnotationRenderer.Render([], 0, 0, strokes);
        Assert.Empty(result);
    }

    [Fact]
    public void AnnotationRenderer_TextAndEmoji_PreservesOpaqueAlphaOnDrawnPixels()
    {
        // 40x40 全透明背景，画文字后至少有像素颜色改变且其 Alpha 必须为 255
        const int w = 64;
        const int h = 64;
        var src = new byte[w * h * 4];
        var strokes = new[]
        {
            new AnnotateStroke
            {
                Kind = AnnotateKind.Text,
                B = 255,
                G = 255,
                R = 255,
                Points = [(8, 8)],
                Text = "Hi",
                FontPx = 20,
            },
        };

        var rendered = AnnotationRenderer.Render(src, w, h, strokes);
        var hasDrawnOpaquePixel = false;
        for (var i = 0; i + 3 < rendered.Length; i += 4)
        {
            if (rendered[i] != 0 || rendered[i + 1] != 0 || rendered[i + 2] != 0)
            {
                Assert.Equal(255, rendered[i + 3]);
                hasDrawnOpaquePixel = true;
            }
        }

        Assert.True(hasDrawnOpaquePixel);
    }

    [Fact]
    public void LongShot_Join_OutFinalHeightMatchesBufferRows()
    {
        const int w = 10;
        const int h = 4;
        var frame1 = Enumerable.Repeat((byte)10, w * h * 4).ToArray();
        var frame2 = Enumerable.Repeat((byte)20, w * h * 4).ToArray();

        var joined = LongShot.Join([frame1, frame2], [0, 2], w, h, h + 2, out var finalHeight);

        Assert.Equal(h + 2, finalHeight);
        Assert.Equal(w * finalHeight * 4, joined.Length);
    }

    [Fact]
    public void AnnotationRenderer_MosaicBrushIncremental_MatchesFullBrush()
    {
        const int w = 96;
        const int h = 96;
        var src = new byte[w * h * 4];
        for (var i = 0; i < src.Length; i += 4)
        {
            src[i] = (byte)(i % 251);
            src[i + 1] = (byte)((i * 3) % 251);
            src[i + 2] = (byte)((i * 7) % 251);
            src[i + 3] = 255;
        }

        (int X, int Y)[] points = [(20, 20), (40, 35), (65, 60)];
        var full = AnnotationRenderer.MosaicBrush(src, w, h, points, radius: 14, block: 12, out var fullTrunc);
        Assert.False(fullTrunc);

        var seen = new HashSet<long>();
        var inc = new List<AnnotationRenderer.MosaicBlock>();
        (int X, int Y)? prev = null;
        foreach (var pt in points)
        {
            inc.AddRange(AnnotationRenderer.MosaicBrushIncremental(src, w, h, prev, pt, radius: 14, block: 12, seen, out var stepTrunc));
            Assert.False(stepTrunc);
            prev = pt;
        }

        Assert.Equal(full.Count, inc.Count);
        Assert.Equal(full.ToHashSet(), inc.ToHashSet());
    }

    [Fact]
    public void BarcodeService_Scan_BlankOrInvalid_ReturnsNull()
    {
        Assert.Null(BarcodeService.Scan([], 0, 0));
        Assert.Null(BarcodeService.Scan(new byte[64 * 64 * 4], 64, 64));
    }

    [Fact]
    public void BarcodeService_Scan_OversizedQr_DecodesAndScalesCoordinatesBack()
    {
        var writer = new ZXing.BarcodeWriterPixelData
        {
            Format = ZXing.BarcodeFormat.QR_CODE,
            Options = new ZXing.Common.EncodingOptions
            {
                Width = 2000,
                Height = 2000,
                Margin = 4,
            },
        };
        var pixelData = writer.Write("https://example.com/snapflow");

        var result = BarcodeService.Scan(pixelData.Pixels, pixelData.Width, pixelData.Height);

        Assert.NotNull(result);
        Assert.Equal("https://example.com/snapflow", result!.Text);
        Assert.True(result.IsUrl);
        Assert.InRange(result.Left, 0, pixelData.Width - 1);
        Assert.InRange(result.Top, 0, pixelData.Height - 1);
        Assert.True(result.Width > 200);
        Assert.True(result.Left + result.Width <= pixelData.Width);
        Assert.True(result.Top + result.Height <= pixelData.Height);
    }
}
