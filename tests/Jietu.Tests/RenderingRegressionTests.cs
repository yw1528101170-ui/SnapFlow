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
}
