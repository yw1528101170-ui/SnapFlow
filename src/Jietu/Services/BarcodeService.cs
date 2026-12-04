using ZXing;
using ZXing.Common;

namespace Jietu;

internal record BarcodeResult(
    string Text,
    string Format,
    bool IsUrl,
    int Left,
    int Top,
    int Width,
    int Height
);

internal static class BarcodeService
{
    private const int MaxScanSide = 1600;

    private static readonly Dictionary<DecodeHintType, object> DefaultHints = new()
    {
        [DecodeHintType.TRY_HARDER] = true,
        [DecodeHintType.POSSIBLE_FORMATS] = new List<BarcodeFormat>
        {
            BarcodeFormat.QR_CODE,
            BarcodeFormat.DATA_MATRIX,
            BarcodeFormat.CODE_128,
            BarcodeFormat.EAN_13,
            BarcodeFormat.CODE_39,
            BarcodeFormat.UPC_A,
        },
    };

    public static BarcodeResult? Scan(byte[] bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < (long)width * height * 4)
        {
            return null;
        }

        try
        {
            var scanPixels = bgraPixels;
            var scanW = width;
            var scanH = height;
            var scaleBack = 1.0;

            var maxDim = Math.Max(width, height);
            if (maxDim > MaxScanSide)
            {
                var step = (maxDim + MaxScanSide - 1) / MaxScanSide;
                scanW = Math.Max(1, width / step);
                scanH = Math.Max(1, height / step);
                scanPixels = DownsampleNearestBgra(bgraPixels, width, height, scanW, scanH, step);
                scaleBack = step;
            }

            var luminance = new RGBLuminanceSource(scanPixels, scanW, scanH, RGBLuminanceSource.BitmapFormat.BGRA32);
            var binarizer = new HybridBinarizer(luminance);
            var binBitmap = new BinaryBitmap(binarizer);

            var reader = new MultiFormatReader();
            var result = reader.decode(binBitmap, DefaultHints);
            if (result == null || string.IsNullOrWhiteSpace(result.Text))
            {
                return null;
            }

            var points = result.ResultPoints;
            int minX = width;
            int minY = height;
            int maxX = 0;
            int maxY = 0;
            if (points != null && points.Length > 0)
            {
                foreach (var p in points)
                {
                    var px = (int)Math.Round(p.X * scaleBack);
                    var py = (int)Math.Round(p.Y * scaleBack);
                    minX = Math.Min(minX, px);
                    minY = Math.Min(minY, py);
                    maxX = Math.Max(maxX, px);
                    maxY = Math.Max(maxY, py);
                }
            }
            else
            {
                minX = 0;
                minY = 0;
                maxX = width;
                maxY = height;
            }

            var text = result.Text.Trim();
            var isUrl = Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

            return new BarcodeResult(
                text,
                result.BarcodeFormat.ToString(),
                isUrl,
                Math.Clamp(minX, 0, width),
                Math.Clamp(minY, 0, height),
                Math.Max(1, Math.Min(width, maxX) - Math.Clamp(minX, 0, width)),
                Math.Max(1, Math.Min(height, maxY) - Math.Clamp(minY, 0, height))
            );
        }
        catch (ReaderException)
        {
            // "没找到条码"是正常结果（选区里本来就没有），不是异常；
            // 每次松开选区都会扫一次，不能让它刷日志。
            return null;
        }
        catch (Exception ex)
        {
            Log.Info("条码识别跳过: " + ex.Message);
            return null;
        }
    }

    private static byte[] DownsampleNearestBgra(byte[] src, int srcW, int srcH, int dstW, int dstH, int step)
    {
        var dst = new byte[dstW * dstH * 4];
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Min(y * step, srcH - 1);
            var srcRow = sy * srcW * 4;
            var dstRow = y * dstW * 4;
            for (var x = 0; x < dstW; x++)
            {
                var sx = Math.Min(x * step, srcW - 1);
                var sIdx = srcRow + sx * 4;
                var dIdx = dstRow + x * 4;
                dst[dIdx] = src[sIdx];
                dst[dIdx + 1] = src[sIdx + 1];
                dst[dIdx + 2] = src[sIdx + 2];
                dst[dIdx + 3] = src[sIdx + 3];
            }
        }

        return dst;
    }
}
