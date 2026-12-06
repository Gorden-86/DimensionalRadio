using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App;

/// <summary>
/// 调用 Windows 资源管理器原生 Shell 接口读取视频缩略图与分辨率（宽×高）。
/// 零 FFmpeg / 第三方库依赖，直接复用系统解码器与缩略图缓存；建议在 STA 线程上调用。
/// </summary>
internal static class ShellVideoInfo
{
    private static readonly Guid IidShellItemImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly Guid IidShellItem2 = new("7E9FB0D3-919F-4307-AB2E-9B1860310C93");

    // System.Video.FrameWidth / System.Video.FrameHeight（资源管理器“详细信息”同款属性键）
    private static readonly PropertyKey PkeyVideoFrameWidth = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 3);
    private static readonly PropertyKey PkeyVideoFrameHeight = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 4);

    public static ImageSource? TryGetThumbnail(string filePath, int width = 240, int height = 136)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        IShellItemImageFactory? factory = null;
        var hBitmap = IntPtr.Zero;
        try
        {
            var hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItemImageFactory, out var unk);
            if (hr != 0 || unk is null) return null;

            factory = (IShellItemImageFactory)unk;
            // SIIGBF_THUMBNAILONLY (0x08) | SIIGBF_BIGGERSIZEOK (0x01)：只取真实缩略图，避免返回通用文件图标。
            hr = factory.GetImage(new NativeSize(width, height), 0x09, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;

            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    public static string? TryGetResolution(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

        IShellItem2? item = null;
        try
        {
            var hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, IidShellItem2, out var unk);
            if (hr != 0 || unk is null) return null;

            item = (IShellItem2)unk;
            var keyW = PkeyVideoFrameWidth;
            var keyH = PkeyVideoFrameHeight;
            if (item.GetUInt32(ref keyW, out var w) != 0 || w == 0) return null;
            if (item.GetUInt32(ref keyH, out var h) != 0 || h == 0) return null;

            return FormatQualityLabel(w, h);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>按视频短边像素折算为直观清晰度档位，兼容横屏与竖屏。</summary>
    private static string FormatQualityLabel(uint width, uint height)
    {
        var shortEdge = Math.Min(width, height);
        return shortEdge switch
        {
            >= 2000 => "4K",
            >= 1350 => "2K",
            >= 1000 => "1080P",
            >= 680 => "720P",
            >= 440 => "480P",
            >= 320 => "360P",
            _ => "240P"
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int cx, int cy)
    {
        public readonly int Cx = cx;
        public readonly int Cy = cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid Fmtid = fmtid;
        public uint Pid = pid;
    }

    [ComImport]
    [Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [ComImport]
    [Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName();
        void GetAttributes();
        void Compare();
        void GetPropertyStore();
        void GetPropertyStoreWithCreateObject();
        void GetPropertyStoreForKeys();
        void GetPropertyDescriptionList();
        void Update();
        void GetProperty();
        void GetCLSID();
        void GetFileTime();
        void GetInt32();
        void GetString();

        [PreserveSig]
        int GetUInt32(ref PropertyKey key, out uint value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
