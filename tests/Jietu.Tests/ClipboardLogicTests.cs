using System.Text;

namespace Jietu.Tests;

public sealed class ClipFormatTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void ShouldKeep_PlainOuterHtmlIsDropped()
    {
        var plain = Utf8("<html><body><!--StartFragment-->E:\\jietu\\src<!--EndFragment--></body></html>");
        var plainRtf = Encoding.ASCII.GetBytes("{\\rtf1 \\b0 hi}");
        Assert.False(ClipFormat.ShouldKeep("E:\\jietu\\src", plain, plainRtf));
    }

    [Fact]
    public void ShouldKeep_KeepsMeaningfulFormatting()
    {
        var bold = Utf8("<html><body><!--StartFragment--><b>你好</b><!--EndFragment--></body></html>");
        var link = Utf8("<a href=\"https://example.com\">hi</a>");
        var boldRtf = Encoding.ASCII.GetBytes("{\\rtf1 \\b hi}");
        Assert.True(ClipFormat.ShouldKeep("你好", bold, null));
        Assert.True(ClipFormat.ShouldKeep("hi", link, null));
        Assert.True(ClipFormat.ShouldKeep("hi", null, boldRtf));
    }

    [Fact]
    public void ShouldKeep_DropsUnboldedRtf()
    {
        var plainRtf = Encoding.ASCII.GetBytes("{\\rtf1 \\b0 hi}");
        Assert.False(ClipFormat.ShouldKeep("hi", null, plainRtf));
    }
}

public sealed class HashingTests
{
    // SHA-256("abc") 的标准向量（Convert.ToHexString 输出大写），钉死哈希算法与大小写不被悄悄更换。
    private const string AbcSha256 = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";

    [Fact]
    public void OfText_MatchesKnownVector()
    {
        Assert.Equal(AbcSha256, Hashing.OfText("abc"));
    }

    [Fact]
    public void OfBytes_MatchesTextForSameUtf8()
    {
        Assert.Equal(Hashing.OfText("abc"), Hashing.OfBytes(Encoding.UTF8.GetBytes("abc")));
    }

    [Fact]
    public void OfBytes_DistinguishesInputs()
    {
        Assert.NotEqual(Hashing.OfBytes([1, 2, 3]), Hashing.OfBytes([1, 2, 4]));
        Assert.Equal(Hashing.OfBytes([1, 2, 3]), Hashing.OfBytes([1, 2, 3]));
    }

    [Fact]
    public void OfRich_SeparatesTextFromAttachments()
    {
        var html = Encoding.UTF8.GetBytes("<b>hi</b>");
        Assert.NotEqual(Hashing.OfRich("hi", null, null), Hashing.OfRich("hi", html, null));
        Assert.Equal(Hashing.OfRich("hi", html, null), Hashing.OfRich("hi", html, null));
    }

    [Fact]
    public void OfRich_MatchesCanonicalConcatenatedHashLayout()
    {
        const string text = "你好 SnapFlow";
        var html = Encoding.UTF8.GetBytes("<b>你好</b>");
        var rtf = Encoding.ASCII.GetBytes(@"{\rtf1\ansi hi}");

        var textBytes = Encoding.UTF8.GetBytes(text);
        var expected = new byte[4 + textBytes.Length + 4 + html.Length + rtf.Length];
        BitConverter.TryWriteBytes(expected.AsSpan(0), textBytes.Length);
        textBytes.CopyTo(expected.AsSpan(4));
        BitConverter.TryWriteBytes(expected.AsSpan(4 + textBytes.Length), html.Length);
        html.CopyTo(expected.AsSpan(8 + textBytes.Length));
        rtf.CopyTo(expected.AsSpan(8 + textBytes.Length + html.Length));

        Assert.Equal(Hashing.OfBytes(expected), Hashing.OfRich(text, html, rtf));
    }
}

public sealed class DibImageTests
{
    [Fact]
    public void Build_TryRead_RoundTrip()
    {
        var pixels = new byte[2 * 2 * 4];
        pixels[2] = 255; // 第一个像素的 R 分量
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
        }

        var dib = DibImage.Build(pixels, 2, 2);
        Assert.True(DibImage.TryRead(dib, out var back, out var width, out var height));
        Assert.Equal(2, width);
        Assert.Equal(2, height);
        Assert.Equal(16, back.Length);
        Assert.Equal(255, back[2]);
        Assert.Equal(0, back[0]);
    }

    [Fact]
    public void TryRead_RejectsShortBuffer()
    {
        Assert.False(DibImage.TryRead(new byte[10], out _, out _, out _));
    }

    [Fact]
    public void TryRead_RejectsIntMinValueHeightWithoutThrowing()
    {
        var dib = new byte[40];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(4).CopyTo(dib, 4);
        BitConverter.GetBytes(int.MinValue).CopyTo(dib, 8);
        BitConverter.GetBytes((ushort)32).CopyTo(dib, 14);

        Assert.False(DibImage.TryRead(dib, out _, out _, out _));
    }
}

public sealed class FileDropTests
{
    [Fact]
    public void Build_Parse_RoundTrip()
    {
        var paths = new List<string> { @"C:\a\b.txt", @"C:\c\d e.png" };
        var parsed = FileDrop.Parse(FileDrop.Build(paths));
        Assert.Equal(paths, parsed);
    }

    [Fact]
    public void Parse_RejectsShortData()
    {
        Assert.Empty(FileDrop.Parse(new byte[5]));
    }
}

public sealed class ImageAndBarcodeSafetyTests
{
    [Fact]
    public void TryReadImageSize_ParsesPngBmpGifJpegAndWebpDimensions()
    {
        // PNG 640x480
        var png = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        new byte[] { (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 12);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16, 4), 640);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20, 4), 480);
        Assert.True(ImageBytes.TryReadImageSize(png, out var pw, out var ph));
        Assert.Equal((640, 480), (pw, ph));

        // BMP 320x240 top-down (-240)
        var bmp = new byte[26];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(320).CopyTo(bmp, 18);
        BitConverter.GetBytes(-240).CopyTo(bmp, 22);
        Assert.True(ImageBytes.TryReadImageSize(bmp, out var bw, out var bh));
        Assert.Equal((320, 240), (bw, bh));

        // GIF89a 128x96
        var gif = new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x80, 0x00, 0x60, 0x00 };
        Assert.True(ImageBytes.TryReadImageSize(gif, out var gw, out var gh));
        Assert.Equal((128, 96), (gw, gh));

        // JPEG SOF0 800x600 (segLen = 11 => 2+2+1+2+2+1+3 = 13 + 2 SOI = 15 bytes)
        var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x02, 0x58, 0x03, 0x20, 0x01, 0x01, 0x11, 0x00 };
        Assert.True(ImageBytes.TryReadImageSize(jpg, out var jw, out var jh));
        Assert.Equal((800, 600), (jw, jh));

        // WebP VP8X 1024x768
        var webp = new byte[30];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(webp, 0);
        System.Text.Encoding.ASCII.GetBytes("WEBP").CopyTo(webp, 8);
        System.Text.Encoding.ASCII.GetBytes("VP8X").CopyTo(webp, 12);
        webp[24] = 0xFF; webp[25] = 0x03; webp[26] = 0x00; // 1023 -> 1024
        webp[27] = 0xFF; webp[28] = 0x02; webp[29] = 0x00; // 767 -> 768
        Assert.True(ImageBytes.TryReadImageSize(webp, out var ww, out var wh));
        Assert.Equal((1024, 768), (ww, wh));
    }

    [Fact]
    public void BarcodeService_Scan_RejectsOverflowingDimensionsSafely()
    {
        Assert.Null(BarcodeService.Scan(new byte[4], 65536, 32768));
        Assert.Null(BarcodeService.Scan(new byte[4], 0, 100));
    }
}
