using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// libmpv client API 的最小封装。
///
/// 用 NativeLibrary 动态加载而不是静态 DllImport —— libmpv 需要用户自备 DLL，
/// 静态 DllImport 在 DLL 缺失时会在首次调用直接崩掉，动态加载能把失败变成可处理的返回值。
/// </summary>
internal sealed class MpvInterop : IDisposable
{
    private const int FormatDouble = 5;
    private const int EventNone = 0;
    private const int Success = 0;

    private readonly IntPtr _library;
    private IntPtr _handle;
    private bool _disposed;

    // 委托字段保持引用，防止 GC 回收。
    private readonly CreateDelegate _create;
    private readonly InitializeDelegate _initialize;
    private readonly SetOptionStringDelegate _setOptionString;
    private readonly SetPropertyStringDelegate _setPropertyString;
    private readonly GetPropertyDoubleDelegate _getPropertyDouble;
    private readonly GetPropertyStringDelegate _getPropertyString;
    private readonly CommandDelegate _command;
    private readonly WaitEventDelegate _waitEvent;
    private readonly TerminateDelegate _terminate;
    private readonly FreeDelegate _free;

    private MpvInterop(IntPtr library)
    {
        _library = library;
        _create = Bind<CreateDelegate>("mpv_create");
        _initialize = Bind<InitializeDelegate>("mpv_initialize");
        _setOptionString = Bind<SetOptionStringDelegate>("mpv_set_option_string");
        _setPropertyString = Bind<SetPropertyStringDelegate>("mpv_set_property_string");
        _getPropertyDouble = Bind<GetPropertyDoubleDelegate>("mpv_get_property");
        _getPropertyString = Bind<GetPropertyStringDelegate>("mpv_get_property");
        _command = Bind<CommandDelegate>("mpv_command");
        _waitEvent = Bind<WaitEventDelegate>("mpv_wait_event");
        _terminate = Bind<TerminateDelegate>("mpv_terminate_destroy");
        _free = Bind<FreeDelegate>("mpv_free");
    }

    public static MpvInterop? TryLoad(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath)) return null;

        try
        {
            var library = NativeLibrary.Load(dllPath);
            return new MpvInterop(library);
        }
        catch
        {
            return null;
        }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    public bool Create()
    {
        _handle = _create();
        return _handle != IntPtr.Zero;
    }

    public bool Initialize() => _handle != IntPtr.Zero && _initialize(_handle) == Success;

    public bool SetOption(string name, string value) =>
        _handle != IntPtr.Zero && _setOptionString(_handle, name, value) == Success;

    public bool SetProperty(string name, string value) =>
        _handle != IntPtr.Zero && _setPropertyString(_handle, name, value) == Success;

    public bool GetPropertyDouble(string name, out double value)
    {
        value = 0;
        if (_handle == IntPtr.Zero) return false;

        var buffer = Marshal.AllocHGlobal(sizeof(double));
        try
        {
            var result = _getPropertyDouble(_handle, name, FormatDouble, buffer);
            value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(buffer));
            return result == Success;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public string? GetPropertyString(string name)
    {
        if (_handle == IntPtr.Zero) return null;
        var format = 1; // MPV_FORMAT_STRING
        var result = _getPropertyString(_handle, name, format, out var pointer);
        if (result != Success || pointer == IntPtr.Zero) return null;

        try
        {
            return Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            _free(pointer);
        }
    }

    /// <summary>执行带参数的命令（路径含空格也安全）。参数不含 NULL 结尾，由这里补。</summary>
    public bool Command(params string[] arguments)
    {
        if (_handle == IntPtr.Zero || arguments.Length == 0) return false;

        var pointers = new IntPtr[arguments.Length + 1];
        try
        {
            for (var i = 0; i < arguments.Length; i++)
                pointers[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);

            return _command(_handle, pointers) == Success;
        }
        finally
        {
            foreach (var pointer in pointers)
            {
                if (pointer != IntPtr.Zero) Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    /// <summary>清空事件队列，避免 libmpv 内部积压。timeout=0 立即返回。</summary>
    public void DrainEvents()
    {
        if (_handle == IntPtr.Zero) return;

        while (true)
        {
            var eventPtr = _waitEvent(_handle, 0);
            if (eventPtr == IntPtr.Zero) return;
            if (Marshal.ReadInt32(eventPtr) == EventNone) return;
        }
    }

    public void Terminate()
    {
        if (_handle != IntPtr.Zero && !_disposed)
        {
            _terminate(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Terminate();
        if (_library != IntPtr.Zero) NativeLibrary.Free(_library);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitializeDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetOptionStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetPropertyStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyDoubleDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyStringDelegate(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CommandDelegate(IntPtr ctx, IntPtr[] args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr WaitEventDelegate(IntPtr ctx, double timeout);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TerminateDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeDelegate(IntPtr data);
}
