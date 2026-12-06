using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 让任务栏预览显示正在播放的专辑封面。
///
/// 走 DWM 的 iconic 位图：先告诉系统"这张图我自己画"，
/// 系统要图的时候发两种消息过来 ——
/// WM_DWMSENDICONICTHUMBNAIL 是任务栏上那个小缩略图，
/// WM_DWMSENDICONICLIVEPREVIEWBITMAP 是鼠标悬停弹出的大预览。
///
/// 只交一张 160×160 的正方形封面，不画文字也不补齐成系统给的横条。
/// DWM 那个请求尺寸只管上限，小图照收，自己居中摆，比例不会被拉歪，
/// 所以在 300×160 的横画布上拼版式纯属自找麻烦。
///
/// 位图按尺寸缓存，同尺寸再来直接复用；切歌、开关变化才作废重画 ——
/// 窗口消息回调里不能做解码和绘制，DWM 等超时就退回窗口快照了。
/// </summary>
internal static class TaskbarThumbnail
{
    // 这两个编号出自 DWMWINDOWATTRIBUTE 枚举，别按顺序猜：
    // 5 是 CAPTION_BUTTON_BOUNDS（要 RECT，会回 E_INSUFFICIENTBUFFER），4 是 ALLOW_NCPAINT。
    private const int DwmwaForceIconicRepresentation = 7;
    private const int DwmwaHasIconicBitmap = 10;
    private const int WmDwmSendIconicThumbnail = 0x0323;
    private const int WmDwmSendIconicLivePreviewBitmap = 0x0326;
    private const int BiRgb = 0;
    private const uint DibRgbColors = 0;

    // 交给 DWM 的封面边长。系统请求的上限比这个大时就按这个给。
    private const int ThumbSide = 160;

    private static IntPtr _hwnd;
    private static HwndSource? _source;
    private static byte[]? _cover;
    private static BitmapSource? _image;
    private static bool _enabled;
    private static bool _iconicActive;

    /// <summary>只有同时满足“用户开启”且“当前有可用封面”时，才接管 DWM 任务栏缩略图；无封面退回系统窗口快照。</summary>
    private static bool ShouldUseIconic => _enabled && _image is not null;

    // 缩略图按尺寸缓存。DWM 用的是自己的副本，这张句柄可以一直留着复用。
    private static IntPtr _thumbBitmap;
    private static int _thumbWidth;
    private static int _thumbHeight;

    // 大预览同理，按客户区尺寸缓存。
    private static IntPtr _liveBitmap;
    private static int _liveWidth;
    private static int _liveHeight;

    private static bool _loggedThumb;

    /// <summary>主窗口有句柄之后挂上，开关和封面都往这里推。</summary>
    internal static void Attach(IntPtr hwnd)
    {
        if (_hwnd == hwnd) return;

        Detach();

        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(OnMessage);

        Apply();
    }

    internal static void Detach()
    {
        _source?.RemoveHook(OnMessage);
        _source = null;
        _hwnd = IntPtr.Zero;

        Drop();
    }

    internal static void SetEnabled(bool enabled)
    {
        if (enabled == _enabled) return;

        _enabled = enabled;
        Apply();
    }

    /// <summary>换歌就换封面，缓存作废；有图切封面模式，无图切回系统默认窗口缩略图。</summary>
    internal static void SetCover(byte[]? cover)
    {
        if (ReferenceEquals(cover, _cover)) return;

        _cover = cover;
        _image = Decode(cover);

        if (ShouldUseIconic != _iconicActive)
        {
            Apply();
            return;
        }

        Refresh();
    }

    /// <summary>内容变了：丢掉画好的，再通知 DWM 来取新的。</summary>
    private static void Refresh()
    {
        Drop();

        if (_iconicActive && _hwnd != IntPtr.Zero) DwmInvalidateIconicBitmaps(_hwnd);
    }

    private static void Apply()
    {
        if (_hwnd == IntPtr.Zero) return;

        var active = ShouldUseIconic;
        _iconicActive = active;
        var on = active ? 1 : 0;

        // 顺序不能换：DWM 要求窗口先声明"我有 iconic 图"，才能强制它一直用这张图。
        Report("HAS_ICONIC_BITMAP", DwmSetWindowAttribute(_hwnd, DwmwaHasIconicBitmap, ref on, sizeof(int)));
        Report("FORCE_ICONIC_REPRESENTATION", DwmSetWindowAttribute(_hwnd, DwmwaForceIconicRepresentation, ref on, sizeof(int)));

        // 开关或封面有无状态一翻就让系统重画，不然会挂着上一次那张。
        Drop();
        DwmInvalidateIconicBitmaps(_hwnd);

        RadioLog.Info($"任务栏缩略图：{(active ? "封面模式" : "窗口默认")}（开关={_enabled}，有封面={_image is not null}，句柄 {_hwnd.ToInt64():X}）");
    }

    private static void Report(string name, int result)
    {
        if (result != 0) RadioLog.Warn($"任务栏缩略图：DwmSetWindowAttribute({name}) 失败 0x{result:X8}");
    }

    private static IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmDwmSendIconicThumbnail && message != WmDwmSendIconicLivePreviewBitmap) return IntPtr.Zero;

        // 关着或当前没有封面就不给图，让系统退回默认的窗口快照。
        if (!ShouldUseIconic) return IntPtr.Zero;

        if (message == WmDwmSendIconicThumbnail)
        {
            // 微软的约定跟直觉反着：HIWORD 是最大宽，LOWORD 是最大高。
            // 这只是上限，比它小多少都收，所以给正方形封面。
            var width = (int)((lParam >> 16) & 0xFFFF);
            var height = (int)(lParam & 0xFFFF);

            if (width <= 0 || height <= 0) return IntPtr.Zero;

            var side = Math.Min(ThumbSide, Math.Min(width, height));
            var bitmap = Thumb(side);
            if (bitmap == IntPtr.Zero) return IntPtr.Zero;

            var result = DwmSetIconicThumbnail(hwnd, bitmap, 0);
            if (result != 0)
            {
                RadioLog.Warn($"任务栏缩略图：DwmSetIconicThumbnail 失败 0x{result:X8}");
                return IntPtr.Zero;
            }

            handled = true;

            if (!_loggedThumb)
            {
                _loggedThumb = true;
                RadioLog.Info($"任务栏缩略图：系统要 {width}×{height}，提交 {side}×{side}");
            }

            return IntPtr.Zero;
        }

        // 大预览没有尺寸要求，但不能超过窗口客户区，否则 DWM 不收。
        if (!GetClientRect(hwnd, out var client)) return IntPtr.Zero;

        var clientWidth = client.Right - client.Left;
        var clientHeight = client.Bottom - client.Top;

        if (clientWidth <= 0 || clientHeight <= 0) return IntPtr.Zero;

        var previewSide = Math.Min(ThumbSide, Math.Min(clientWidth, clientHeight));
        var preview = Live(previewSide);
        if (preview == IntPtr.Zero) return IntPtr.Zero;

        var origin = default(NativePoint);
        var previewResult = DwmSetIconicLivePreviewBitmap(hwnd, preview, ref origin, 0);
        if (previewResult != 0)
        {
            RadioLog.Warn($"任务栏缩略图：DwmSetIconicLivePreviewBitmap 失败 0x{previewResult:X8}");
            return IntPtr.Zero;
        }

        handled = true;

        return IntPtr.Zero;
    }

    private static IntPtr Thumb(int side)
    {
        if (_thumbBitmap != IntPtr.Zero && _thumbWidth == side && _thumbHeight == side)
        {
            return _thumbBitmap;
        }

        Release(ref _thumbBitmap);
        _thumbBitmap = Render(side, side);
        _thumbWidth = side;
        _thumbHeight = side;

        return _thumbBitmap;
    }

    private static IntPtr Live(int side)
    {
        if (_liveBitmap != IntPtr.Zero && _liveWidth == side && _liveHeight == side)
        {
            return _liveBitmap;
        }

        Release(ref _liveBitmap);
        _liveBitmap = Render(side, side);
        _liveWidth = side;
        _liveHeight = side;

        return _liveBitmap;
    }

    /// <summary>把两张缓存都丢掉。</summary>
    private static void Drop()
    {
        Release(ref _thumbBitmap);
        Release(ref _liveBitmap);

        _thumbWidth = 0;
        _thumbHeight = 0;
        _liveWidth = 0;
        _liveHeight = 0;
    }

    private static void Release(ref IntPtr bitmap)
    {
        if (bitmap == IntPtr.Zero) return;

        DeleteObject(bitmap);
        bitmap = IntPtr.Zero;
    }

    /// <summary>画一张正方形，里面只有封面。</summary>
    private static IntPtr Render(int width, int height)
    {
        try
        {
            var visual = new DrawingVisual();

            using (var context = visual.RenderOpen())
            {
                DrawCover(context, width, height);
            }

            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);

            var stride = width * 4;
            var pixels = new byte[stride * height];
            target.CopyPixels(pixels, stride, 0);

            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = BiRgb
            };

            var info = new BitmapInfo { Header = header };
            var bitmap = CreateDIBSection(IntPtr.Zero, ref info, DibRgbColors, out var bits, IntPtr.Zero, 0);

            if (bitmap == IntPtr.Zero) return IntPtr.Zero;

            Marshal.Copy(pixels, 0, bits, pixels.Length);

            return bitmap;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("任务栏缩略图：画封面失败", exception);
            return IntPtr.Zero;
        }
    }

    private static void DrawCover(DrawingContext context, int width, int height)
    {
        // 没封面的时候给一块深灰，别让系统退回窗口快照。
        if (_image is null)
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x1F)), null,
                new Rect(0, 0, width, height));
            return;
        }

        context.DrawImage(_image, new Rect(0, 0, width, height));
    }

    private static BitmapSource? Decode(byte[]? bytes) => ArtworkImage.Create(bytes, ThumbSide);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public int Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits,
        IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicThumbnail(IntPtr hwnd, IntPtr bitmap, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicLivePreviewBitmap(IntPtr hwnd, IntPtr bitmap, ref NativePoint origin, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmInvalidateIconicBitmaps(IntPtr hwnd);
}
