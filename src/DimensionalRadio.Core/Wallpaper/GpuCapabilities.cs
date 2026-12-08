using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 通过 DXGI 枚举本机硬件显卡，并读取 NVIDIA 驱动版本，判断 RTX VSR / RTX HDR 与 Intel VSR 支持情况。
/// 只做轻量硬件与驱动门槛检测；若检测异常则默认放行，避免误伤可用设备。
/// </summary>
public sealed record GpuCapabilities(
    bool SupportsNvidiaVsr,
    bool SupportsNvidiaRtxHdr,
    bool SupportsIntelVsr,
    double? NvidiaDriverVersion,
    IReadOnlyList<string> AdapterNames)
{
    private const uint VendorNvidia = 0x10DE;
    private const uint VendorIntel = 0x8086;
    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    // NVIDIA 官方最低驱动要求：RTX VSR >= 530.00，RTX Video HDR >= 551.23。
    private const double MinDriverForVsr = 530.00;
    private const double MinDriverForRtxHdr = 551.23;

    private static readonly Lazy<GpuCapabilities> Cached = new(DetectCore);

    public static GpuCapabilities Current => Cached.Value;

    private static GpuCapabilities DetectCore()
    {
        var names = new List<string>();
        var hasNvidiaRtx = false;
        var hasIntel = false;

        IntPtr factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            var hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr < 0 || factory == IntPtr.Zero)
                return new GpuCapabilities(true, true, true, null, []);

            var enumAdapters1 = GetVTableDelegate<EnumAdapters1Delegate>(factory, 12);

            for (uint i = 0; ; i++)
            {
                hr = enumAdapters1(factory, i, out var adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == IntPtr.Zero)
                    break;

                try
                {
                    var getDesc1 = GetVTableDelegate<GetDesc1Delegate>(adapter, 10);
                    if (getDesc1(adapter, out var desc) >= 0)
                    {
                        if ((desc.Flags & DxgiAdapterFlagSoftware) != 0)
                            continue;

                        var name = desc.Description?.Trim() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(name)) names.Add(name);

                        if (desc.VendorId == VendorNvidia &&
                            name.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                        {
                            hasNvidiaRtx = true;
                        }
                        else if (desc.VendorId == VendorIntel)
                        {
                            hasIntel = true;
                        }
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }

            if (names.Count == 0)
                return new GpuCapabilities(true, true, true, null, []);

            var nvDriver = hasNvidiaRtx ? TryReadNvidiaDriverVersion() : null;
            var supportsVsr = hasNvidiaRtx && (nvDriver is null || nvDriver.Value >= MinDriverForVsr);
            var supportsHdr = hasNvidiaRtx && (nvDriver is null || nvDriver.Value >= MinDriverForRtxHdr);

            var driverText = nvDriver is double d ? d.ToString("0.00", CultureInfo.InvariantCulture) : "未知";
            RadioLog.Info($"显卡检测：[{string.Join(" / ", names)}]（NV 驱动 {driverText}）→ RTX_VSR={supportsVsr}, RTX_HDR={supportsHdr}, Intel_VSR={hasIntel}");
            return new GpuCapabilities(supportsVsr, supportsHdr, hasIntel, nvDriver, names);
        }
        catch (Exception ex)
        {
            RadioLog.Warn("DXGI 显卡检测失败，默认放行画质选项", ex);
            return new GpuCapabilities(true, true, true, null, []);
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    /// <summary>
    /// 从注册表显示适配器类中读取 NVIDIA WDDM 驱动号（如 32.0.15.6636 → 566.36）。
    /// </summary>
    private static double? TryReadNvidiaDriverVersion()
    {
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey is null) return null;

            double? best = null;
            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                using var sub = classKey.OpenSubKey(subName);
                if (sub is null) continue;

                var provider = sub.GetValue("ProviderName") as string;
                if (string.IsNullOrWhiteSpace(provider) ||
                    !provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    continue;

                var raw = sub.GetValue("DriverVersion") as string;
                var parsed = ParseNvidiaWddmVersion(raw);
                if (parsed is double v && (best is null || v > best.Value))
                    best = v;
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    private static double? ParseNvidiaWddmVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Trim().Split('.');
        if (parts.Length < 4) return null;

        // WDDM 编码规则：32.0.15.6636 取后两段拼成 "156636" 的末五位 "56636" → 566.36。
        var tail = (parts[^2] + parts[^1].PadLeft(4, '0'));
        if (tail.Length < 5) return null;
        var last5 = tail[^5..];
        var formatted = $"{last5[..3]}.{last5[3..]}";
        return double.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static T GetVTableDelegate<T>(IntPtr comObject, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comObject);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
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

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
}
