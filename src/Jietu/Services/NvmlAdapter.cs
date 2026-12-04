using System.Runtime.InteropServices;
using System.Text;

namespace Jietu;

/// <summary>
/// NVIDIA NVML 硬件监控适配器 (显卡利用率、温度、专有显存)
/// </summary>
internal sealed class NvmlAdapter : IDisposable
{
    public readonly record struct GpuSnapshot(
        float UsagePercent,
        float Temperature,
        ulong MemoryUsedBytes,
        ulong MemoryTotalBytes,
        string Name);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    private delegate int NvmlInitDelegate();
    private delegate int NvmlShutdownDelegate();
    private delegate int NvmlDeviceGetCountDelegate(out uint deviceCount);
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);
    private delegate int NvmlDeviceGetNameDelegate(IntPtr device, StringBuilder name, uint length);
    private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, int sensorType, out uint temp);
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(IntPtr device, out NvmlUtilization rates);
    private delegate int NvmlDeviceGetMemoryInfoDelegate(IntPtr device, out NvmlMemory mem);

    private IntPtr _dllHandle = IntPtr.Zero;
    private IntPtr _deviceHandle = IntPtr.Zero;
    private bool _initialized;
    private string _gpuName = "GPU";

    private NvmlShutdownDelegate? _shutdown;
    private NvmlDeviceGetTemperatureDelegate? _getTemperature;
    private NvmlDeviceGetUtilizationRatesDelegate? _getUtilizationRates;
    private NvmlDeviceGetMemoryInfoDelegate? _getMemoryInfo;

    public bool IsAvailable => _initialized && _deviceHandle != IntPtr.Zero;

    public void Initialize()
    {
        try
        {
            if (!NativeLibrary.TryLoad("nvml.dll", out _dllHandle))
            {
                return;
            }

            var initPtr = NativeLibrary.GetExport(_dllHandle, "nvmlInit_v2");
            var init = Marshal.GetDelegateForFunctionPointer<NvmlInitDelegate>(initPtr);
            if (init() != 0)
            {
                Cleanup();
                return;
            }

            _shutdown = Marshal.GetDelegateForFunctionPointer<NvmlShutdownDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlShutdown"));
            var getCount = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetCountDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetCount_v2"));
            var getHandle = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetHandleByIndexDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetHandleByIndex_v2"));
            var getName = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetNameDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetName"));

            _getTemperature = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetTemperatureDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetTemperature"));
            _getUtilizationRates = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetUtilizationRatesDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetUtilizationRates"));
            _getMemoryInfo = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetMemoryInfoDelegate>(NativeLibrary.GetExport(_dllHandle, "nvmlDeviceGetMemoryInfo"));

            if (getCount(out var count) == 0 && count > 0)
            {
                if (getHandle(0, out _deviceHandle) == 0 && _deviceHandle != IntPtr.Zero)
                {
                    var sb = new StringBuilder(64);
                    if (getName(_deviceHandle, sb, 64) == 0)
                    {
                        _gpuName = sb.ToString();
                    }

                    _initialized = true;
                    Log.Info($"NVML initialized: {_gpuName}");
                }
            }

            if (!_initialized)
            {
                Cleanup();
            }
        }
        catch (Exception ex)
        {
            Log.Error("NVML init failed: " + ex.Message);
            Cleanup();
        }
    }

    private void Cleanup()
    {
        _initialized = false;
        _deviceHandle = IntPtr.Zero;
        if (_dllHandle != IntPtr.Zero)
        {
            try { _shutdown?.Invoke(); } catch { }
            try { NativeLibrary.Free(_dllHandle); } catch { }
            _dllHandle = IntPtr.Zero;
        }
    }

    public GpuSnapshot Sample()
    {
        if (!_initialized || _deviceHandle == IntPtr.Zero)
        {
            return new GpuSnapshot(0f, -1f, 0UL, 0UL, "GPU");
        }

        try
        {
            float utilPercent = 0f;
            if (_getUtilizationRates != null && _getUtilizationRates(_deviceHandle, out var util) == 0)
            {
                utilPercent = util.Gpu;
            }

            float temp = -1f;
            if (_getTemperature != null && _getTemperature(_deviceHandle, 0, out var t) == 0)
            {
                temp = t;
            }

            ulong memUsed = 0;
            ulong memTotal = 0;
            if (_getMemoryInfo != null && _getMemoryInfo(_deviceHandle, out var mem) == 0)
            {
                memUsed = mem.Used;
                memTotal = mem.Total;
            }

            return new GpuSnapshot(utilPercent, temp, memUsed, memTotal, _gpuName);
        }
        catch
        {
            return new GpuSnapshot(0f, -1f, 0UL, 0UL, _gpuName);
        }
    }

    public void Dispose() => Cleanup();
}
