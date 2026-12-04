using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Jietu;

/// <summary>
/// 帧率采集。
/// Windows 没有「免注入读取游戏渲染帧率」的公开接口（PresentMon 走 ETW 需要管理员与内核会话），
/// 因此这里用合成器的呈现计数（<c>DwmGetCompositionTimingInfo</c> 的 <c>cFramesDisplayed</c>
/// ——已显示的唯一帧数）做每秒差分，得到「屏幕实际刷新出来的帧数」。
/// 注意 DWM 文档：cFramesDisplayed 要在第二次调用后才有效，构造函数里的首次调用正是为此预热。
/// 部分环境（远程会话、受限令牌）该接口不可用，此时降级为显示器的刷新率，
/// 并在界面上如实标注为 HZ 而不是 FPS。
/// </summary>
internal sealed class FrameRateMeter
{
    private readonly bool _compositionAvailable;
    private ulong _lastPresented;
    private long _lastTimestamp;
    private float _lastFps;

    public FrameRateMeter()
    {
        RefreshHz = QueryRefreshHz();
        _compositionAvailable = TryReadPresented(out _lastPresented);
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>显示器刷新率（主屏），永远可用。</summary>
    public int RefreshHz { get; }

    /// <summary>是否能读到合成器帧计数（决定 UI 显示 FPS 还是 HZ）。</summary>
    public bool IsMeasured => _compositionAvailable;

    /// <summary>取一次采样：返回自上次调用以来的平均帧率。</summary>
    public float Sample()
    {
        if (!_compositionAvailable)
        {
            return RefreshHz;
        }

        long now = Stopwatch.GetTimestamp();
        double seconds = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;

        if (!TryReadPresented(out var presented))
        {
            return _lastFps;
        }

        ulong delta = presented >= _lastPresented ? presented - _lastPresented : 0;
        _lastPresented = presented;

        if (seconds < 0.2 || seconds > 5.0)
        {
            return _lastFps;
        }

        // 合成器每秒可能多呈现 1~2 帧，这里做一次轻微钳制，避免出现 61/62 这类抖值
        _lastFps = (float)Math.Clamp(delta / seconds, 0.0, RefreshHz * 2.0);
        return _lastFps;
    }

    private static bool TryReadPresented(out ulong presented)
    {
        presented = 0;
        var info = new TimingInfo { CbSize = (uint)Marshal.SizeOf<TimingInfo>() };
        if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) != 0)
        {
            return false;
        }

        presented = info.CFramesDisplayed;
        return presented > 0;
    }

    private static int QueryRefreshHz()
    {
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
        {
            return 60;
        }

        try
        {
            int hz = GetDeviceCaps(dc, VRefresh);
            return hz is >= 24 and <= 500 ? hz : 60;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    #region Win32

    private const int VRefresh = 116;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct Ratio
    {
        public uint Numerator;
        public uint Denominator;
    }

    /// <summary>
    /// DWM_TIMING_INFO（dwmapi.h 顶部的 pshpack1.h 按 1 字节紧凑对齐），共 <b>292 字节</b>：
    /// UNSIGNED_RATIO={UINT32 分子, UINT32 分母}（8 字节），QPC_TIME/DWM_FRAME_COUNT 均为 8 字节，
    /// cbSize 必须填 292 否则 DwmGetCompositionTimingInfo 返回 0x88980090 (MILERR_MISMATCHED_SIZE)。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct TimingInfo
    {
        public uint CbSize;                  // @0
        public Ratio RateRefresh;            // @4
        public ulong QpcRefreshPeriod;       // @12
        public Ratio RateCompose;            // @20
        public ulong QpcVBlank;              // @28
        public ulong CRefresh;               // @36
        public uint CDxRefresh;              // @44
        public ulong QpcCompose;             // @48
        public ulong CFrame;                 // @56
        public uint CDxPresent;              // @64
        public ulong CRefreshFrame;          // @68
        public ulong CFrameSubmitted;        // @76
        public uint CDxPresentSubmitted;     // @84
        public ulong CFrameConfirmed;        // @88
        public uint CDxPresentConfirmed;     // @96
        public ulong CRefreshConfirmed;      // @100
        public uint CDxRefreshConfirmed;     // @108
        public ulong CFramesLate;            // @112
        public uint CFramesOutstanding;      // @120
        public ulong CFrameDisplayed;        // @124
        public ulong QpcFrameDisplayed;      // @132
        public ulong CRefreshFrameDisplayed; // @140
        public ulong CFrameComplete;         // @148
        public ulong QpcFrameComplete;       // @156
        public ulong CFramePending;          // @164
        public ulong QpcFramePending;        // @172
        public ulong CFramesDisplayed;       // @180 ← 已显示的唯一帧数（FPS 差分来源）
        public ulong CFramesComplete;        // @188
        public ulong CFramesPending;         // @196
        public ulong CFramesAvailable;       // @204
        public ulong CFramesDropped;         // @212
        public ulong CFramesMissed;          // @220
        public ulong CRefreshNextDisplayed;  // @228
        public ulong CRefreshNextPresented;  // @236
        public ulong CRefreshesDisplayed;    // @244
        public ulong CRefreshesPresented;    // @252
        public ulong CRefreshStarted;        // @260
        public ulong CPixelsReceived;        // @268
        public ulong CPixelsDrawn;           // @276
        public ulong CBuffersEmpty;          // @284
    }                                        // 共 292 字节

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref TimingInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);

    #endregion
}
