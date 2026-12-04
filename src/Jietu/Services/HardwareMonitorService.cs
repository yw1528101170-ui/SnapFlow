using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Jietu;

public sealed record HardwareMetrics(
    float GpuUsagePercent,
    float GpuTemperature,
    ulong GpuMemoryUsedBytes,
    ulong GpuMemoryTotalBytes,
    string GpuName,
    float CpuUsagePercent,
    float CpuFrequencyGhz,
    float RamUsagePercent,
    ulong RamUsedBytes,
    ulong RamTotalBytes,
    long NetDownloadSpeedBytesPerSec,
    long NetUploadSpeedBytesPerSec,
    float FrameRate,
    bool FrameRateMeasured,
    int RefreshRateHz);

public sealed class HardwareMonitorService : IDisposable
{
    public event Action<HardwareMetrics>? MetricsUpdated;

    private readonly System.Threading.Timer _timer;
    private readonly NvmlAdapter _nvml = new();
    private readonly FrameRateMeter _frameRate = new();
    private readonly DxgiPdhGpuAdapter _dxgiPdh = new();
    private float _cpuBaseFreqGhz;
    private float _lastValidGhz;

    // 服务级 PDH 查询：CPU 实时频率与网卡速率共用，一次 Collect 同时刷新两组计数器。
    private PdhQuery? _servicePdh;
    private IntPtr _cpuPerfCounter;
    private IntPtr _netRecvCounter;
    private IntPtr _netSentCounter;
    private readonly PdhArrayBuffer _netRecvBuffer = new();
    private readonly PdhArrayBuffer _netSentBuffer = new();
    private readonly List<(string Instance, double Value)> _netRecvItems = new();
    private readonly List<(string Instance, double Value)> _netSentItems = new();
    private readonly List<(string Name, double TotalBytesPerSec)> _netRates = new();
    private string? _netActiveAdapter;

    // CPU 计算差值缓存
    private long _prevCpuIdle;
    private long _prevCpuKernel;
    private long _prevCpuUser;
    private bool _hasCpuSnapshot;

    // 网络计算差值缓存（PDH 不可用时的 .NET IPv4 兜底）
    private long _prevBytesRecv;
    private long _prevBytesSent;
    private DateTime _prevNetTime = DateTime.MinValue;
    private NetworkInterface[] _netInterfaces = [];
    private DateTime _netInterfacesTime = DateTime.MinValue;

    private readonly object _sampleGate = new();
    private volatile bool _disposed;
    private volatile bool _enabled = false;
    private bool _useNvml;
    private bool _initialized;
    private readonly int _intervalMs;
    private int _ticking;

    public HardwareMonitorService(int intervalMs = 1000)
    {
        _intervalMs = intervalMs;
        _timer = new System.Threading.Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _cpuBaseFreqGhz = QueryCpuBaseFrequency();
        _nvml.Initialize();
        _useNvml = _nvml.IsAvailable;
        if (!_useNvml)
        {
            _dxgiPdh.Initialize();
        }

        InitializeServicePdh();

        // 首次预采快照
        SnapshotCpu();
        SnapshotNet();
    }

    private void InitializeServicePdh()
    {
        var query = PdhQuery.TryOpen();
        if (query == null)
        {
            return;
        }

        _cpuPerfCounter = query.AddCounter(@"\Processor Information(_Total)\% Processor Performance");
        _netRecvCounter = query.AddCounter(@"\Network Interface(*)\Bytes Received/sec");
        _netSentCounter = query.AddCounter(@"\Network Interface(*)\Bytes Sent/sec");
        // 速率计数器需要两个原始样本才有格式化值，先埋第一个，100ms 后的首个 tick 补第二个
        query.Collect();
        _servicePdh = query;
    }

    private readonly object _timerGate = new();

    /// <summary>
    /// 开关采样。悬浮窗关闭时完全停止轮询，避免常驻 CPU 与 PDH 采集开销。
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value)
            {
                lock (_sampleGate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    EnsureInitialized();
                    // 重新启用时重置差值基线，避免把停机期间的时间算进使用率。
                    SnapshotCpu();
                    SnapshotNet();
                    _servicePdh?.Collect();
                }
            }

            lock (_timerGate)
            {
                if (_disposed || _enabled == value)
                {
                    return;
                }

                _enabled = value;
                _timer.Change(value ? 100 : Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    private void OnTick(object? state)
    {
        if (_disposed || !_enabled) return;
        // 自排程 + 重入哨兵：周期触发模式下采样偶发超过间隔（PDH/GPU 卡顿）时
        // 两个回调会并发执行——同一 PdhQuery 并发 Collect 非线程安全，
        // PdhArrayBuffer 的 FreeHGlobal/重分配与共享可变状态同样会踩踏。
        // 改为"跑完一次再续约"，从根上消除重入。
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var metrics = Sample();
            MetricsUpdated?.Invoke(metrics);
        }
        catch (Exception ex)
        {
            Log.Error("HardwareMonitor sampling error: " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
            lock (_timerGate)
            {
                if (!_disposed && _enabled)
                {
                    _timer.Change(_intervalMs, Timeout.Infinite);
                }
            }
        }
    }

    public HardwareMetrics Sample()
    {
        lock (_sampleGate)
        {
            if (_disposed)
            {
                return new HardwareMetrics(
                    0f, -1f, 0UL, 0UL, "GPU",
                    0f, 0f, 0f, 0UL, 0UL, 0, 0,
                    0f, false, _frameRate.RefreshHz);
            }

            // 一次 Collect 同时刷新 CPU 频率与网卡速率计数器
            _servicePdh?.Collect();

            // 1. CPU
            float cpuUsage = SampleCpuUsage();
            float cpuGhz = SampleCpuFrequency();

            // 2. RAM
            var (ramUsage, ramUsed, ramTotal) = SampleRam();

            // 3. 网络
            var (downSpeed, upSpeed) = SampleNetSpeed();

            // 4. GPU (优先 NVML；若不可用则一次性切换到 DXGI+PDH，之后不再反复判断)
            // NVML 与 DXGI+PDH 都不可用时给显式的「不可用」快照：温度 -1 表示无数据，名称不能为 null。
            var gpu = _useNvml
                ? _nvml.Sample()
                : new NvmlAdapter.GpuSnapshot(0f, -1f, 0UL, 0UL, "GPU");
            if (!_useNvml && _dxgiPdh.IsAvailable)
            {
                var fallback = _dxgiPdh.Sample();
                gpu = new NvmlAdapter.GpuSnapshot(
                    fallback.UsagePercent,
                    -1f,
                    fallback.MemoryUsedBytes,
                    fallback.MemoryTotalBytes,
                    fallback.Name);
            }

            float frameRate = _frameRate.Sample();

            return new HardwareMetrics(
                GpuUsagePercent: gpu.UsagePercent,
                GpuTemperature: gpu.Temperature,
                GpuMemoryUsedBytes: gpu.MemoryUsedBytes,
                GpuMemoryTotalBytes: gpu.MemoryTotalBytes,
                GpuName: gpu.Name,
                CpuUsagePercent: cpuUsage,
                CpuFrequencyGhz: cpuGhz,
                RamUsagePercent: ramUsage,
                RamUsedBytes: ramUsed,
                RamTotalBytes: ramTotal,
                NetDownloadSpeedBytesPerSec: downSpeed,
                NetUploadSpeedBytesPerSec: upSpeed,
                FrameRate: frameRate,
                FrameRateMeasured: _frameRate.IsMeasured,
                RefreshRateHz: _frameRate.RefreshHz);
        }
    }

    #region CPU 采样

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

    private void SnapshotCpu()
    {
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _prevCpuIdle = idle;
            _prevCpuKernel = kernel;
            _prevCpuUser = user;
            _hasCpuSnapshot = true;
        }
    }

    private float SampleCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return 0f;
        }

        if (!_hasCpuSnapshot)
        {
            _prevCpuIdle = idle;
            _prevCpuKernel = kernel;
            _prevCpuUser = user;
            _hasCpuSnapshot = true;
            return 0f;
        }

        var idleDiff = idle - _prevCpuIdle;
        var kernelDiff = kernel - _prevCpuKernel;
        var userDiff = user - _prevCpuUser;

        _prevCpuIdle = idle;
        _prevCpuKernel = kernel;
        _prevCpuUser = user;

        var total = kernelDiff + userDiff;
        if (total <= 0) return 0f;

        var usage = (float)((total - idleDiff) * 100.0 / total);
        return Math.Clamp(usage, 0f, 100f);
    }

    /// <summary>
    /// 实时频率 = 基频 × % Processor Performance（任务管理器"速度"的同款口径，
    /// 大于基频即睿频）。读不到时返回 0，显示端会隐藏频率而不是编造数值。
    /// </summary>
    private float SampleCpuFrequency()
    {
        if (_cpuBaseFreqGhz <= 0f || _cpuPerfCounter == IntPtr.Zero)
        {
            return 0f;
        }

        if (PdhInterop.TryReadSingle(_cpuPerfCounter, out var pct) && pct > 0)
        {
            _lastValidGhz = HardwareMonitorLogic.ComputeGhz(_cpuBaseFreqGhz, pct);
        }

        // 计数器偶发无数据（两次 Collect 间隔太近）时沿用上一有效值，避免副值闪空
        return _lastValidGhz;
    }

    /// <summary>注册表 ~MHz 是 BIOS 上报的基频（本机 i5-12490F 为 2995MHz）；读不到返回 0，UI 隐藏频率。</summary>
    private static float QueryCpuBaseFrequency()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key != null)
            {
                var val = key.GetValue("~MHz");
                if (val is int mhz && mhz > 0)
                {
                    return (float)Math.Round(mhz / 1000.0, 2);
                }
            }
        }
        catch
        {
            // 忽略注册表异常
        }
        return 0f;
    }

    #endregion

    #region 内存采样

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;

        public static MEMORYSTATUSEX Create()
        {
            return new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static (float percent, ulong used, ulong total) SampleRam()
    {
        var mem = MEMORYSTATUSEX.Create();
        if (GlobalMemoryStatusEx(ref mem))
        {
            var total = mem.ullTotalPhys;
            var avail = mem.ullAvailPhys;
            var used = total > avail ? total - avail : 0UL;
            var percent = total > 0 ? (float)(used * 100.0 / total) : (float)mem.dwMemoryLoad;
            return (percent, used, total);
        }
        return (0f, 0UL, 0UL);
    }

    #endregion

    #region 网络采样

    /// <summary>
    /// PDH Network Interface 计数器（IPv4+IPv6 全统计，任务管理器网卡页同源）。
    /// 只展示吞吐最大的一张网卡：VPN TUN / Hyper-V 虚拟网桥会让同一份流量计两次，求和会虚高一倍。
    /// </summary>
    private (long downSpeed, long upSpeed) SampleNetSpeed()
    {
        if (_netRecvCounter != IntPtr.Zero && _netSentCounter != IntPtr.Zero &&
            _netRecvBuffer.Read(_netRecvCounter, _netRecvItems, allowZero: true) &&
            _netSentBuffer.Read(_netSentCounter, _netSentItems, allowZero: true))
        {
            _netRates.Clear();
            foreach (var (name, recv) in _netRecvItems)
            {
                if (IsTunnelOrLoopbackNetInstance(name))
                {
                    continue;
                }

                var sent = LookupNetValue(_netSentItems, name);
                _netRates.Add((name, recv + sent));
            }

            // 补齐仅出现在发送集合里的网卡（纯上行或下载集合漏记的实例）
            foreach (var (sentName, sentValue) in _netSentItems)
            {
                if (IsTunnelOrLoopbackNetInstance(sentName))
                {
                    continue;
                }

                if (!ContainsNetAdapter(_netRecvItems, sentName))
                {
                    _netRates.Add((sentName, sentValue));
                }
            }

            var chosen = HardwareMonitorLogic.SelectNetAdapter(_netRates, _netActiveAdapter);
            if (chosen == null)
            {
                return (0, 0);
            }

            _netActiveAdapter = chosen;
            long down = (long)Math.Max(0, LookupNetValue(_netRecvItems, chosen));
            long up = (long)Math.Max(0, LookupNetValue(_netSentItems, chosen));
            return (down, up);
        }

        return SampleNetSpeedFallback();
    }

    private static double LookupNetValue(List<(string Instance, double Value)> items, string adapterName)
    {
        foreach (var (name, value) in items)
        {
            if (string.Equals(name, adapterName, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }
        return 0.0;
    }

    private static bool ContainsNetAdapter(List<(string Instance, double Value)> items, string adapterName)
    {
        foreach (var (name, _) in items)
        {
            if (string.Equals(name, adapterName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>排除回环与隧道伪网卡：流量要么是主机内部通信，要么已在物理网卡上计过一次。</summary>
    private static bool IsTunnelOrLoopbackNetInstance(string name)
        => name.Contains("loopback", StringComparison.OrdinalIgnoreCase)
            || name.Contains("isatap", StringComparison.OrdinalIgnoreCase)
            || name.Contains("teredo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("6to4", StringComparison.OrdinalIgnoreCase);

    private void SnapshotNet()
    {
        try
        {
            var (recv, sent) = ReadNetBytes();
            _prevBytesRecv = recv;
            _prevBytesSent = sent;
            _prevNetTime = DateTime.UtcNow;
        }
        catch
        {
            // 忽略初始网络采样异常
        }
    }

    /// <summary>
    /// 网卡列表变化极少，缓存 30 秒，避免每秒枚举一次所有适配器。
    /// </summary>
    private NetworkInterface[] NetInterfaces()
    {
        var now = DateTime.UtcNow;
        if (_netInterfaces.Length > 0 && (now - _netInterfacesTime).TotalSeconds < 30)
        {
            return _netInterfaces;
        }

        var list = new List<NetworkInterface>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            list.Add(ni);
        }

        _netInterfaces = list.ToArray();
        _netInterfacesTime = now;
        return _netInterfaces;
    }

    private (long recv, long sent) ReadNetBytes()
    {
        long recv = 0;
        long sent = 0;
        foreach (var ni in NetInterfaces())
        {
            var stats = ni.GetIPv4Statistics();
            recv += stats.BytesReceived;
            sent += stats.BytesSent;
        }

        return (recv, sent);
    }

    /// <summary>.NET 差值兜底（仅 PDH 打不开时使用；只有 IPv4 计数）。</summary>
    private (long downSpeed, long upSpeed) SampleNetSpeedFallback()
    {
        try
        {
            var (recv, sent) = ReadNetBytes();

            var now = DateTime.UtcNow;
            var elapsedSec = (now - _prevNetTime).TotalSeconds;
            if (elapsedSec <= 0.05)
            {
                return (0, 0);
            }

            var downDiff = Math.Max(0, recv - _prevBytesRecv);
            var upDiff = Math.Max(0, sent - _prevBytesSent);

            _prevBytesRecv = recv;
            _prevBytesSent = sent;
            _prevNetTime = now;

            var downSpeed = (long)(downDiff / elapsedSec);
            var upSpeed = (long)(upDiff / elapsedSec);
            return (downSpeed, upSpeed);
        }
        catch
        {
            return (0, 0);
        }
    }

    #endregion

    public void Dispose()
    {
        using var done = new ManualResetEventSlim(false, spinCount: 0);
        bool timerSignaled;
        lock (_timerGate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            timerSignaled = _timer.Dispose(done.WaitHandle);
        }

        // 先停轮询并等在飞回调真正退出，再释放 PDH/NVML 等原生资源：
        // 否则回调可能正拿着这些指针做 P/Invoke（NVML 委托在 NativeLibrary.Free
        // 之后是悬垂函数指针），退出时直接 AV。等待上限放宽到 2 个采样周期加余量。
        if (timerSignaled && !done.Wait(2500))
        {
            Log.Info("HardwareMonitor 退出等待在飞采样回调超时");
        }

        lock (_sampleGate)
        {
            _nvml.Dispose();
            _dxgiPdh.Dispose();
            _servicePdh?.Dispose();
            _netRecvBuffer.Dispose();
            _netSentBuffer.Dispose();
        }
    }
}
