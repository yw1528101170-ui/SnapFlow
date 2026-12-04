using System.Runtime.InteropServices;

namespace Jietu;

/// <summary>
/// 32 位自上而下（top-down）DIB 位图与兼容内存 DC 的安全封装，
/// 统一创建、BitBlt 抓屏与 GDI/DC 句柄回收，消除各模块重复样板。
/// </summary>
internal sealed class DibSection : IDisposable
{
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldBmp;

    private DibSection(IntPtr memDc, IntPtr dib, IntPtr oldBmp, IntPtr bits, int width, int height)
    {
        _memDc = memDc;
        _dib = dib;
        _oldBmp = oldBmp;
        Bits = bits;
        Width = width;
        Height = height;
    }

    public IntPtr Dc => _memDc;
    public IntPtr Bits { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public static DibSection? TryCreate(int width, int height, IntPtr existingScreenDc = default)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var ownsScreenDc = existingScreenDc == IntPtr.Zero;
        var screenDc = ownsScreenDc ? NativeMethods.GetDC(IntPtr.Zero) : existingScreenDc;
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldBmp = IntPtr.Zero;
        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return null;
            }

            var info = new NativeMethods.BitmapInfo
            {
                Header = new NativeMethods.BitmapInfoHeader
                {
                    BiSize = 40,
                    BiWidth = width,
                    BiHeight = -height, // Top-down，与 GDI+ / BGRA 扫描线一致
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = NativeMethods.BiRgb,
                },
            };

            dib = NativeMethods.CreateDIBSection(screenDc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            oldBmp = NativeMethods.SelectObject(memDc, dib);
            var result = new DibSection(memDc, dib, oldBmp, bits, width, height);
            memDc = IntPtr.Zero;
            dib = IntPtr.Zero;
            oldBmp = IntPtr.Zero;
            return result;
        }
        finally
        {
            if (oldBmp != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memDc, oldBmp);
            }

            if (dib != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(dib);
            }

            if (memDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memDc);
            }

            if (ownsScreenDc)
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    public bool BitBltFrom(IntPtr sourceDc, int srcX, int srcY, uint rop)
        => _memDc != IntPtr.Zero && NativeMethods.BitBlt(_memDc, 0, 0, Width, Height, sourceDc, srcX, srcY, rop);

    public void CopyTo(byte[] destination)
        => Marshal.Copy(Bits, destination, 0, Width * Height * 4);

    public void Dispose()
    {
        if (_memDc != IntPtr.Zero && _oldBmp != IntPtr.Zero)
        {
            NativeMethods.SelectObject(_memDc, _oldBmp);
        }

        if (_dib != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_dib);
        }

        if (_memDc != IntPtr.Zero)
        {
            NativeMethods.DeleteDC(_memDc);
        }

        _oldBmp = IntPtr.Zero;
        _dib = IntPtr.Zero;
        _memDc = IntPtr.Zero;
        Bits = IntPtr.Zero;
        Width = 0;
        Height = 0;
    }
}
