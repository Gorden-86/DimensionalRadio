using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DimensionalRadio.Plugins.SystemMonitor;

/// <summary>单次采样快照。</summary>
internal sealed record HardwareSnapshot(
    string CpuName,
    double CpuPercent,
    double? CpuClockGHz,
    string GpuName,
    double GpuPercent,
    double? GpuTempC,
    double? GpuMemUsedGb,
    double? GpuMemTotalGb,
    double? GpuPowerW,
    double RamPercent,
    double RamUsedGb,
    double RamTotalGb,
    double NetDownBps,
    double NetUpBps);

/// <summary>
/// 免管理员权限的硬件遥测采集器：
/// - CPU：GetSystemTimes + CallNtPowerInformation 主频；
/// - GPU：优先动态加载 nvml.dll（免权限直接取 N 卡负载/温度/显存/功耗），无 N 卡时自动回退 PDH GPU 3D 引擎计数；
/// - 内存：GlobalMemoryStatusEx；
/// - 网速：NetworkInterface 统计实时上下行速率。
/// </summary>
internal sealed class HardwareTelemetry : IDisposable
{
    private readonly string _cpuName;
    private readonly NvmlProbe? _nvml;
    private readonly PdhGpuProbe? _pdhGpu;
    private readonly string _fallbackGpuName;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpu;

    private long _prevRx;
    private long _prevTx;
    private DateTime _prevNetTime;
    private bool _hasPrevNet;

    public HardwareTelemetry()
    {
        _cpuName = ReadCpuName();
        _fallbackGpuName = ReadRegistryGpuName();
        _nvml = NvmlProbe.TryCreate();
        if (_nvml is null)
            _pdhGpu = PdhGpuProbe.TryCreate();

        // 预热第一帧基准差值
        SampleCpuPercent();
        SampleNetwork();
    }

    public HardwareSnapshot Sample()
    {
        var cpuPct = SampleCpuPercent();
        var cpuGhz = ReadCpuClockGHz();
        var (ramPct, ramUsed, ramTotal) = SampleMemory();
        var (down, up) = SampleNetwork();

        string gpuName;
        double gpuPct;
        double? gpuTemp = null;
        double? gpuMemUsed = null;
        double? gpuMemTotal = null;
        double? gpuPower = null;

        if (_nvml is not null && _nvml.TrySample(out var nv))
        {
            gpuName = nv.Name;
            gpuPct = nv.Utilization;
            gpuTemp = nv.TemperatureC;
            gpuMemUsed = nv.MemUsedGb;
            gpuMemTotal = nv.MemTotalGb;
            gpuPower = nv.PowerW;
        }
        else
        {
            gpuName = _fallbackGpuName;
            gpuPct = _pdhGpu?.SamplePercent() ?? 0;
        }

        return new HardwareSnapshot(
            CpuName: _cpuName,
            CpuPercent: Math.Clamp(cpuPct, 0, 100),
            CpuClockGHz: cpuGhz,
            GpuName: gpuName,
            GpuPercent: Math.Clamp(gpuPct, 0, 100),
            GpuTempC: gpuTemp,
            GpuMemUsedGb: gpuMemUsed,
            GpuMemTotalGb: gpuMemTotal,
            GpuPowerW: gpuPower,
            RamPercent: Math.Clamp(ramPct, 0, 100),
            RamUsedGb: ramUsed,
            RamTotalGb: ramTotal,
            NetDownBps: down,
            NetUpBps: up);
    }

    public void Dispose()
    {
        _nvml?.Dispose();
        _pdhGpu?.Dispose();
    }

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        var idle = ToUInt64(idleFt);
        var kernel = ToUInt64(kernelFt);
        var user = ToUInt64(userFt);

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        var dIdle = idle - _prevIdle;
        var dKernel = kernel - _prevKernel;
        var dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = dKernel + dUser;
        if (total == 0) return 0;
        var busy = total > dIdle ? total - dIdle : 0;
        return busy * 100.0 / total;
    }

    private static double? ReadCpuClockGHz()
    {
        try
        {
            var count = Environment.ProcessorCount;
            var structSize = Marshal.SizeOf<ProcessorPowerInformation>();
            var bufferSize = count * structSize;
            var ptr = Marshal.AllocHGlobal(bufferSize);
            try
            {
                const int ProcessorInformation = 11;
                var status = CallNtPowerInformation(ProcessorInformation, IntPtr.Zero, 0, ptr, (uint)bufferSize);
                if (status != 0) return null;

                double sumMhz = 0;
                for (var i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<ProcessorPowerInformation>(IntPtr.Add(ptr, i * structSize));
                    sumMhz += info.CurrentMhz;
                }

                var avgMhz = sumMhz / count;
                return avgMhz > 100 ? avgMhz / 1000.0 : null;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return null;
        }
    }

    private static (double Percent, double UsedGb, double TotalGb) SampleMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return (0, 0, 0);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        var total = status.ullTotalPhys / gb;
        var used = (status.ullTotalPhys - status.ullAvailPhys) / gb;
        var pct = (status.ullTotalPhys - status.ullAvailPhys) * 100.0 / status.ullTotalPhys;
        return (pct, used, total);
    }

    private (double DownBps, double UpBps) SampleNetwork()
    {
        long rx = 0;
        long tx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch
        {
            return (0, 0);
        }

        var now = DateTime.UtcNow;
        if (!_hasPrevNet)
        {
            _prevRx = rx;
            _prevTx = tx;
            _prevNetTime = now;
            _hasPrevNet = true;
            return (0, 0);
        }

        var dt = (now - _prevNetTime).TotalSeconds;
        var dRx = Math.Max(0, rx - _prevRx);
        var dTx = Math.Max(0, tx - _prevTx);
        _prevRx = rx;
        _prevTx = tx;
        _prevNetTime = now;

        if (dt <= 0.05) return (0, 0);
        return (dRx / dt, dTx / dt);
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("ProcessorNameString")?.ToString()?.Trim();
            return ShortenHardwareName(raw, "CPU");
        }
        catch
        {
            return "CPU";
        }
    }

    private static string ReadRegistryGpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
            var raw = key?.GetValue("DriverDesc")?.ToString()?.Trim();
            return ShortenHardwareName(raw, "GPU");
        }
        catch
        {
            return "GPU";
        }
    }

    internal static string ShortenHardwareName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var s = raw
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon ", "Radeon ", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel Core ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("12th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("13th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("14th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Processor", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" CPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" GPU", "", StringComparison.OrdinalIgnoreCase);

        var atIndex = s.IndexOf('@');
        if (atIndex > 0) s = s[..atIndex];

        while (s.Contains("  ", StringComparison.Ordinal))
            s = s.Replace("  ", " ", StringComparison.Ordinal);

        s = s.Trim();
        return s.Length > 24 ? s[..24].TrimEnd() : (s.Length > 0 ? s : fallback);
    }

    private static ulong ToUInt64(FileTime ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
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
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(
        int informationLevel, IntPtr inputBuffer, uint inputBufferLength,
        IntPtr outputBuffer, uint outputBufferLength);

    /// <summary>动态加载系统自带的 nvml.dll，免管理员权限直读 N 卡核心负载/温度/显存/功耗。</summary>
    private sealed class NvmlProbe : IDisposable
    {
        internal readonly record struct NvmlSample(
            string Name, double Utilization, double? TemperatureC,
            double? MemUsedGb, double? MemTotalGb, double? PowerW);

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

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetHandleDelegate(uint index, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetNameDelegate(IntPtr device, byte[] name, uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetUtilDelegate(IntPtr device, out NvmlUtilization util);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetTempDelegate(IntPtr device, uint sensorType, out uint temp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetMemDelegate(IntPtr device, out NvmlMemory memory);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlGetPowerDelegate(IntPtr device, out uint milliwatts);

        private readonly IntPtr _lib;
        private readonly IntPtr _device;
        private readonly string _name;
        private readonly NvmlShutdownDelegate _shutdown;
        private readonly NvmlGetUtilDelegate _getUtil;
        private readonly NvmlGetTempDelegate? _getTemp;
        private readonly NvmlGetMemDelegate? _getMem;
        private readonly NvmlGetPowerDelegate? _getPower;

        private NvmlProbe(
            IntPtr lib, IntPtr device, string name,
            NvmlShutdownDelegate shutdown,
            NvmlGetUtilDelegate getUtil,
            NvmlGetTempDelegate? getTemp,
            NvmlGetMemDelegate? getMem,
            NvmlGetPowerDelegate? getPower)
        {
            _lib = lib;
            _device = device;
            _name = name;
            _shutdown = shutdown;
            _getUtil = getUtil;
            _getTemp = getTemp;
            _getMem = getMem;
            _getPower = getPower;
        }

        public static NvmlProbe? TryCreate()
        {
            IntPtr lib = IntPtr.Zero;
            if (!NativeLibrary.TryLoad("nvml.dll", out lib))
            {
                var sysPath = System.IO.Path.Combine(Environment.SystemDirectory, "nvml.dll");
                if (!NativeLibrary.TryLoad(sysPath, out lib))
                    return null;
            }

            try
            {
                var init = GetProc<NvmlInitDelegate>(lib, "nvmlInit_v2") ?? GetProc<NvmlInitDelegate>(lib, "nvmlInit");
                var shutdown = GetProc<NvmlShutdownDelegate>(lib, "nvmlShutdown");
                var getHandle = GetProc<NvmlGetHandleDelegate>(lib, "nvmlDeviceGetHandleByIndex_v2")
                                ?? GetProc<NvmlGetHandleDelegate>(lib, "nvmlDeviceGetHandleByIndex");
                var getUtil = GetProc<NvmlGetUtilDelegate>(lib, "nvmlDeviceGetUtilizationRates");
                if (init is null || shutdown is null || getHandle is null || getUtil is null)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                if (init() != 0 || getHandle(0, out var device) != 0 || device == IntPtr.Zero)
                {
                    try { shutdown(); } catch { }
                    NativeLibrary.Free(lib);
                    return null;
                }

                var name = "NVIDIA GPU";
                var getName = GetProc<NvmlGetNameDelegate>(lib, "nvmlDeviceGetName");
                if (getName is not null)
                {
                    var buf = new byte[96];
                    if (getName(device, buf, (uint)buf.Length) == 0)
                    {
                        var len = Array.IndexOf(buf, (byte)0);
                        var raw = Encoding.UTF8.GetString(buf, 0, len >= 0 ? len : buf.Length);
                        name = ShortenHardwareName(raw, "NVIDIA GPU");
                    }
                }

                var getTemp = GetProc<NvmlGetTempDelegate>(lib, "nvmlDeviceGetTemperature");
                var getMem = GetProc<NvmlGetMemDelegate>(lib, "nvmlDeviceGetMemoryInfo");
                var getPower = GetProc<NvmlGetPowerDelegate>(lib, "nvmlDeviceGetPowerUsage");

                return new NvmlProbe(lib, device, name, shutdown, getUtil, getTemp, getMem, getPower);
            }
            catch
            {
                NativeLibrary.Free(lib);
                return null;
            }
        }

        public bool TrySample(out NvmlSample sample)
        {
            sample = default;
            try
            {
                if (_getUtil(_device, out var util) != 0)
                    return false;

                double? temp = null;
                if (_getTemp is not null && _getTemp(_device, 0, out var t) == 0)
                    temp = t;

                double? memUsed = null;
                double? memTotal = null;
                if (_getMem is not null && _getMem(_device, out var mem) == 0 && mem.Total > 0)
                {
                    const double gb = 1024.0 * 1024.0 * 1024.0;
                    memUsed = mem.Used / gb;
                    memTotal = mem.Total / gb;
                }

                double? power = null;
                if (_getPower is not null && _getPower(_device, out var mw) == 0 && mw > 0)
                    power = mw / 1000.0;

                sample = new NvmlSample(_name, util.Gpu, temp, memUsed, memTotal, power);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static T? GetProc<T>(IntPtr lib, string name) where T : Delegate
        {
            return NativeLibrary.TryGetExport(lib, name, out var ptr)
                ? Marshal.GetDelegateForFunctionPointer<T>(ptr)
                : null;
        }

        public void Dispose()
        {
            try { _shutdown(); } catch { }
            if (_lib != IntPtr.Zero)
                NativeLibrary.Free(_lib);
        }
    }

    /// <summary>非 N 卡通用 GPU 3D 负载采集（走 Windows 原生 PDH，与任务管理器同源）。</summary>
    private sealed class PdhGpuProbe : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200;
        private const uint PdhMoreData = 0x800007D2;

        private readonly IntPtr _query;
        private readonly IntPtr _counter;

        private PdhGpuProbe(IntPtr query, IntPtr counter)
        {
            _query = query;
            _counter = counter;
            PdhCollectQueryData(_query);
        }

        public static PdhGpuProbe? TryCreate()
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != 0)
                return null;

            if (PdhAddEnglishCounterW(query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out var counter) != 0)
            {
                PdhCloseQuery(query);
                return null;
            }

            return new PdhGpuProbe(query, counter);
        }

        public double SamplePercent()
        {
            if (PdhCollectQueryData(_query) != 0) return 0;

            uint bufSize = 0;
            uint itemCount = 0;
            var status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufSize == 0 || itemCount == 0)
                return 0;

            var ptr = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                if (PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufSize, ref itemCount, ptr) != 0)
                    return 0;

                var stride = Marshal.SizeOf<PdhFmtCounterValueItem>();
                double sum = 0;
                for (var i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(IntPtr.Add(ptr, i * stride));
                    if (item.Value.CStatus == 0 && !double.IsNaN(item.Value.DoubleValue))
                        sum += item.Value.DoubleValue;
                }
                return Math.Clamp(sum, 0, 100);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero)
                PdhCloseQuery(_query);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValue
        {
            public uint CStatus;
            public double DoubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhFmtCounterValueItem
        {
            public IntPtr SzName;
            public PdhFmtCounterValue Value;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhGetFormattedCounterArrayW(
            IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);
    }
}
