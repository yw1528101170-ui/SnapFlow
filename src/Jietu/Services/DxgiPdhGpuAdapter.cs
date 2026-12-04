using System.Runtime.InteropServices;

namespace Jietu;

/// <summary>
/// 全品牌显卡通用监视适配器（DXGI 1.1 选卡 + PDH GPU 计数器取数，支持 AMD / Intel / NVIDIA）。
/// </summary>
internal sealed class DxgiPdhGpuAdapter : IDisposable
{
    public readonly record struct GpuSnapshot(
        float UsagePercent,
        float Temperature,
        ulong MemoryUsedBytes,
        ulong MemoryTotalBytes,
        string Name);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr thisPtr, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr thisPtr, out DXGI_ADAPTER_DESC1 pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr thisPtr);

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>UMA 判定阈值：专有显存低于它的适配器（核显/虚拟卡）显存占用计入 Shared Usage。</summary>
    private const ulong MinDedicatedVramBytes = 64UL * 1024 * 1024;

    private const float UsageSmoothFactor = 0.35f;

    private sealed record GpuAdapterInfo(ulong Luid, string Name, ulong DedicatedVram);

    private readonly List<GpuAdapterInfo> _adapters = new();
    private ulong _primaryLuid;
    private ulong? _chosenGpuLuid;
    private string _gpuName = "GPU";
    private ulong _totalVram;
    private PdhQuery? _pdhQuery;
    private IntPtr _engineCounter;
    private IntPtr _dedCounter;
    private IntPtr _sharedCounter;
    private readonly PdhArrayBuffer _engineBuffer = new();
    private readonly PdhArrayBuffer _dedBuffer = new();
    private readonly PdhArrayBuffer _sharedBuffer = new();
    private readonly List<(string Instance, double Value)> _engineItems = new();
    private readonly List<(string Instance, double Value)> _dedItems = new();
    private readonly List<(string Instance, double Value)> _sharedItems = new();
    private readonly Dictionary<ulong, float> _usageEwma = new();
    private bool _initialized;
    private readonly object _lock = new();

    public bool IsAvailable => _initialized && _adapters.Count > 0 && _pdhQuery != null;
    public string GpuName => _gpuName;
    public ulong TotalVramBytes => _totalVram;

    public void Initialize()
    {
        lock (_lock)
        {
            if (_initialized) return;
            try
            {
                ProbeDxgiAdapter();
                InitPdh();
                _initialized = _adapters.Count > 0 && _pdhQuery != null;
                if (_initialized)
                {
                    Log.Info($"DXGI+PDH GPU monitor initialized: {_gpuName} (VRAM: {_totalVram / (1024 * 1024)}MB, adapters: {_adapters.Count})");
                }
                else
                {
                    Log.Info($"DXGI+PDH GPU monitor unavailable (adapters: {_adapters.Count}, pdh: {_pdhQuery != null})");
                }
            }
            catch (Exception ex)
            {
                Log.Error("DXGI+PDH init failed: " + ex.Message);
            }
        }
    }

    private void ProbeDxgiAdapter()
    {
        _adapters.Clear();
        var guid = IID_IDXGIFactory1;
        if (CreateDXGIFactory1(ref guid, out var factory) != 0 || factory == IntPtr.Zero) return;

        try
        {
            IntPtr factoryVtbl = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size));

            for (uint i = 0; ; i++)
            {
                if (enumAdapters1(factory, i, out var adapter) != 0 || adapter == IntPtr.Zero) break;

                try
                {
                    IntPtr adapterVtbl = Marshal.ReadIntPtr(adapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size));
                    if (getDesc1(adapter, out var desc) == 0 && (desc.Flags & 2) == 0)
                    {
                        var luid = unchecked((ulong)desc.AdapterLuid);
                        var name = string.IsNullOrWhiteSpace(desc.Description) ? "GPU" : desc.Description.Trim();
                        _adapters.Add(new GpuAdapterInfo(luid, name, (ulong)desc.DedicatedVideoMemory));
                    }
                }
                finally
                {
                    IntPtr adapterVtbl = Marshal.ReadIntPtr(adapter);
                    var rel = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(adapterVtbl, 2 * IntPtr.Size));
                    rel(adapter);
                }
            }

            var primary = _adapters.Count == 0 ? null : _adapters[0];
            foreach (var adapter in _adapters)
            {
                if (primary == null || adapter.DedicatedVram > primary.DedicatedVram)
                {
                    primary = adapter;
                }
            }

            if (primary != null)
            {
                _primaryLuid = primary.Luid;
                _gpuName = primary.Name;
                _totalVram = primary.DedicatedVram;
            }
        }
        finally
        {
            IntPtr factoryVtbl = Marshal.ReadIntPtr(factory);
            var rel = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(factoryVtbl, 2 * IntPtr.Size));
            rel(factory);
        }
    }

    private void InitPdh()
    {
        PdhQuery? query = null;
        try
        {
            query = PdhQuery.TryOpen();
            if (query == null)
            {
                return;
            }

            _pdhQuery?.Dispose();
            _pdhQuery = query;
            _engineCounter = query.AddCounter(@"\GPU Engine(*)\Utilization Percentage");
            _dedCounter = query.AddCounter(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _sharedCounter = query.AddCounter(@"\GPU Adapter Memory(*)\Shared Usage");
            query.Collect();
        }
        catch
        {
            query?.Dispose();
            _pdhQuery = null;
        }
    }

    public GpuSnapshot Sample()
    {
        lock (_lock)
        {
            if (!_initialized || _adapters.Count == 0)
            {
                return new GpuSnapshot(0f, -1f, 0UL, 0UL, _gpuName);
            }

            if (_pdhQuery?.Collect() != true)
            {
                return new GpuSnapshot(0f, -1f, 0UL, _totalVram, _gpuName);
            }

            Dictionary<ulong, float>? usageByLuid = null;
            if (_engineBuffer.Read(_engineCounter, _engineItems))
            {
                usageByLuid = HardwareMonitorLogic.GpuUsageByAdapter(_engineItems);
            }

            UpdateUsageEwma(usageByLuid);
            var chosenLuid = HardwareMonitorLogic.SelectGpuAdapter(_primaryLuid, _usageEwma, _chosenGpuLuid);
            _chosenGpuLuid = chosenLuid;
            var chosen = AdapterByLuid(chosenLuid) ?? AdapterByLuid(_primaryLuid);
            if (chosen == null)
            {
                return new GpuSnapshot(0f, -1f, 0UL, _totalVram, _gpuName);
            }

            var usage = usageByLuid?.GetValueOrDefault(chosen.Luid, 0f) ?? 0f;

            double usedBytes = 0;
            if (_dedBuffer.Read(_dedCounter, _dedItems))
            {
                usedBytes += HardwareMonitorLogic.GpuMemoryForAdapter(_dedItems, chosen.Luid);
            }

            if (chosen.DedicatedVram < MinDedicatedVramBytes && _sharedBuffer.Read(_sharedCounter, _sharedItems))
            {
                usedBytes += HardwareMonitorLogic.GpuMemoryForAdapter(_sharedItems, chosen.Luid);
            }

            return new GpuSnapshot(usage, -1f, (ulong)Math.Max(0, usedBytes), chosen.DedicatedVram, chosen.Name);
        }
    }

    private GpuAdapterInfo? AdapterByLuid(ulong luid)
    {
        foreach (var adapter in _adapters)
        {
            if (adapter.Luid == luid)
            {
                return adapter;
            }
        }

        return null;
    }

    private void UpdateUsageEwma(Dictionary<ulong, float>? raw)
    {
        foreach (var luid in _usageEwma.Keys.ToArray())
        {
            var target = raw != null && raw.TryGetValue(luid, out var value) ? value : 0f;
            _usageEwma[luid] = target * UsageSmoothFactor + _usageEwma[luid] * (1f - UsageSmoothFactor);
        }

        if (raw == null)
        {
            return;
        }

        foreach (var (luid, value) in raw)
        {
            if (!_usageEwma.ContainsKey(luid))
            {
                _usageEwma[luid] = value * UsageSmoothFactor;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _pdhQuery?.Dispose();
            _pdhQuery = null;
            _engineBuffer.Dispose();
            _dedBuffer.Dispose();
            _sharedBuffer.Dispose();
            _initialized = false;
        }
    }
}
