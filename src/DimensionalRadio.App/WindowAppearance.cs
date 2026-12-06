using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DimensionalRadio.App;

/// <summary>
/// 无边框窗口的公共外观。圆角和标题栏配色都在 DWM 那一层做，
/// Win10 认不全这些属性，调用失败就当没这回事。
/// </summary>
internal static class WindowAppearance
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaImmersiveDarkMode = 20;
    private const int DwmwaImmersiveDarkModeLegacy = 19;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;

    /// <summary>套上圆角和深/浅色标题栏。窗口还没拿到句柄时直接跳过。</summary>
    public static void Apply(Window window, bool? dark = null)
    {
        // 透明窗口的轮廓是 WPF 自己按 Border 画的，再让 DWM 套一层圆角，
        // DWM 会在整个窗口矩形外面描一圈 —— 桌面上就多出一个空方框。
        // 这类窗口一律不碰，外观由它自己的 XAML 负责。
        if (window.AllowsTransparency) return;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        // 最大化时铺满整屏，留着圆角会把桌面露出来，交给系统按直角处理。
        var corner = window.WindowState == WindowState.Maximized ? DwmwcpDoNotRound : DwmwcpRound;
        DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));

        var value = (dark ?? !App.IsLightTheme) ? 1 : 0;

        // 20 是 Win11 的深色标题栏属性，19 是 Win10 1809 的。先试新的，失败再试旧的。
        if (DwmSetWindowAttribute(handle, DwmwaImmersiveDarkMode, ref value, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, DwmwaImmersiveDarkModeLegacy, ref value, sizeof(int));
    }

    /// <summary>
    /// 所有窗口加载时统一套一遍，以后新加的插件窗口也不用各自写。
    /// </summary>
    public static void RegisterForAllWindows()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) Apply(window);
            }));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
