using System.Runtime.InteropServices;

namespace AutoDubber.Desktop.Player;

/// <summary>
/// Cross-platform native loader and function-pointer binding for libmpv (Windows, Linux, macOS).
/// </summary>
internal sealed class LibMpvLibrary : IDisposable
{
    private readonly IntPtr _handle;

    public string LoadedPath { get; }

    public CreateDelegate Create { get; }
    public InitializeDelegate Initialize { get; }
    public TerminateDestroyDelegate TerminateDestroy { get; }
    public SetOptionStringDelegate SetOptionString { get; }
    public SetPropertyStringDelegate SetPropertyString { get; }
    public GetPropertyDelegate GetProperty { get; }
    public ObservePropertyDelegate ObserveProperty { get; }
    public CommandDelegate Command { get; }
    public WaitEventDelegate WaitEvent { get; }
    public WakeupDelegate Wakeup { get; }
    public FreeDelegate Free { get; }
    public ErrorStringDelegate ErrorString { get; }

    private LibMpvLibrary(IntPtr handle, string loadedPath)
    {
        _handle = handle;
        LoadedPath = loadedPath;

        Create = Bind<CreateDelegate>("mpv_create");
        Initialize = Bind<InitializeDelegate>("mpv_initialize");
        TerminateDestroy = Bind<TerminateDestroyDelegate>("mpv_terminate_destroy");
        SetOptionString = Bind<SetOptionStringDelegate>("mpv_set_option_string");
        SetPropertyString = Bind<SetPropertyStringDelegate>("mpv_set_property_string");
        GetProperty = Bind<GetPropertyDelegate>("mpv_get_property");
        ObserveProperty = Bind<ObservePropertyDelegate>("mpv_observe_property");
        Command = Bind<CommandDelegate>("mpv_command");
        WaitEvent = Bind<WaitEventDelegate>("mpv_wait_event");
        Wakeup = Bind<WakeupDelegate>("mpv_wakeup");
        Free = Bind<FreeDelegate>("mpv_free");
        ErrorString = Bind<ErrorStringDelegate>("mpv_error_string");
    }

    public static bool TryLoad(out LibMpvLibrary? library, out string? error, string? explicitPath = null)
    {
        foreach (string candidate in EnumerateCandidates(explicitPath))
        {
            if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
            {
                try
                {
                    library = new LibMpvLibrary(handle, candidate);
                    error = null;
                    return true;
                }
                catch (Exception ex)
                {
                    NativeLibrary.Free(handle);
                    library = null;
                    error = $"Loaded '{candidate}', but failed to bind libmpv exports: {ex.Message}";
                    return false;
                }
            }
        }

        library = null;
        error = "libmpv native library could not be found. Place libmpv-2.dll (Windows), libmpv.so.2 (Linux), or libmpv.2.dylib (macOS) in PATH or alongside the application.";
        return false;
    }

    internal static IEnumerable<string> EnumerateCandidates(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            yield return explicitPath;
        }

        string baseDir = AppContext.BaseDirectory;
        if (OperatingSystem.IsWindows())
        {
            string archDir = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
            yield return Path.Combine(baseDir, "libmpv", archDir, "libmpv-2.dll");
            yield return Path.Combine(baseDir, "libmpv-2.dll");
            yield return Path.Combine(baseDir, "mpv-2.dll");
            yield return "libmpv-2.dll";
            yield return "mpv-2.dll";
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(baseDir, "libmpv.2.dylib");
            yield return Path.Combine(baseDir, "libmpv.dylib");
            yield return "/opt/homebrew/lib/libmpv.2.dylib";
            yield return "/usr/local/lib/libmpv.2.dylib";
            yield return "libmpv.2.dylib";
            yield return "libmpv.dylib";
        }
        else
        {
            yield return Path.Combine(baseDir, "libmpv.so.2");
            yield return Path.Combine(baseDir, "libmpv.so");
            yield return "libmpv.so.2";
            yield return "libmpv.so.1";
            yield return "libmpv.so";
        }
    }

    private T Bind<T>(string exportName) where T : Delegate
    {
        IntPtr proc = NativeLibrary.GetExport(_handle, exportName);
        return Marshal.GetDelegateForFunctionPointer<T>(proc);
    }

    public void Dispose()
    {
        NativeLibrary.Free(_handle);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr CreateDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int InitializeDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void TerminateDestroyDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SetOptionStringDelegate(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int SetPropertyStringDelegate(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int GetPropertyDelegate(
        IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        MpvFormat format,
        IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int ObservePropertyDelegate(
        IntPtr ctx,
        ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        MpvFormat format);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int CommandDelegate(IntPtr ctx, IntPtr args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr WaitEventDelegate(IntPtr ctx, double timeout);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void WakeupDelegate(IntPtr ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void FreeDelegate(IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr ErrorStringDelegate(int error);
}

internal enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5
}

internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    EndFile = 7,
    FileLoaded = 8,
    PropertyChange = 22
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventProperty
{
    public IntPtr Name;
    public MpvFormat Format;
    public IntPtr Data;
}
