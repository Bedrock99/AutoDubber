using System.Globalization;
using System.Runtime.InteropServices;

namespace AutoDubber.Desktop.Player;

/// <summary>
/// Managed wrapper over a native libmpv player instance bound to a native window handle (wid).
/// </summary>
public sealed class LibMpvPlayer : IDisposable
{
    private const ulong TimePosUserdata = 1;
    private const ulong PauseUserdata = 2;

    private readonly LibMpvLibrary _lib;
    private readonly Lock _sync = new();
    private IntPtr _mpv;
    private Thread? _eventThread;
    private volatile bool _disposed;

    public LibMpvPlayer(IntPtr windowHandle, string? explicitLibraryPath = null)
    {
        if (!LibMpvLibrary.TryLoad(out LibMpvLibrary? lib, out string? error, explicitLibraryPath) || lib is null)
        {
            throw new DllNotFoundException(error ?? "Unable to load libmpv.");
        }

        _lib = lib;
        _mpv = _lib.Create();
        if (_mpv == IntPtr.Zero)
        {
            _lib.Dispose();
            throw new InvalidOperationException("mpv_create() returned null.");
        }

        try
        {
            ConfigureAndInitialize(windowHandle);
        }
        catch
        {
            _lib.TerminateDestroy(_mpv);
            _mpv = IntPtr.Zero;
            _lib.Dispose();
            throw;
        }
    }

    public string LoadedLibraryPath => _lib.LoadedPath;

    public event Action<TimeSpan>? PositionChanged;
    public event Action<bool>? PauseChanged;
    public event Action? FileLoaded;
    public event Action<string?>? EndFile;

    public void LoadUrl(Uri streamUrl, bool startPaused = true)
    {
        ArgumentNullException.ThrowIfNull(streamUrl);
        SetProperty("pause", startPaused ? "yes" : "no");
        SendCommand("loadfile", streamUrl.ToString(), "replace");
    }

    public void Play() => SetProperty("pause", "no");

    public void Pause() => SetProperty("pause", "yes");

    public void TogglePause() => SendCommand("cycle", "pause");

    public void Stop() => SendCommand("stop");

    public void FrameStepForward() => SendCommand("frame-step");

    public void FrameStepBackward() => SendCommand("frame-back-step");

    public void SetAudioTrack(int? oneBasedAudioTrack) =>
        SetProperty("aid", oneBasedAudioTrack is { } aid ? aid.ToString(CultureInfo.InvariantCulture) : "no");

    public void SetSubtitleTrack(int? oneBasedSubtitleTrack) =>
        SetProperty("sid", oneBasedSubtitleTrack is { } sid ? sid.ToString(CultureInfo.InvariantCulture) : "no");

    public void SetVolume(double percent) =>
        SetProperty("volume", Math.Clamp(percent, 0, 150).ToString("0.#", CultureInfo.InvariantCulture));

    public void SetProperty(string name, string value)
    {
        lock (_sync)
        {
            if (_disposed || _mpv == IntPtr.Zero)
            {
                return;
            }

            int err = _lib.SetPropertyString(_mpv, name, value);
            if (err < 0)
            {
                ThrowMpvError($"set_property({name}={value})", err);
            }
        }
    }

    public void SendCommand(params string[] args)
    {
        if (args.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _mpv == IntPtr.Zero)
            {
                return;
            }

            IntPtr[] ptrs = new IntPtr[args.Length + 1];
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                }

                ptrs[^1] = IntPtr.Zero;
                IntPtr arrayPtr = Marshal.AllocHGlobal(IntPtr.Size * ptrs.Length);
                try
                {
                    Marshal.Copy(ptrs, 0, arrayPtr, ptrs.Length);
                    int err = _lib.Command(_mpv, arrayPtr);
                    if (err < 0)
                    {
                        ThrowMpvError($"command({string.Join(' ', args)})", err);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(arrayPtr);
                }
            }
            finally
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (ptrs[i] != IntPtr.Zero)
                    {
                        Marshal.FreeCoTaskMem(ptrs[i]);
                    }
                }
            }
        }
    }

    private void ConfigureAndInitialize(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            throw new ArgumentException("Native window handle (wid) must not be zero.", nameof(windowHandle));
        }

        SetOption("wid", windowHandle.ToInt64().ToString(CultureInfo.InvariantCulture));
        if (OperatingSystem.IsWindows())
        {
            SetOption("vo", "gpu");
            SetOption("gpu-context", "d3d11");
        }
        SetOption("force-window", "no");
        SetOption("keepaspect-window", "no");
        SetOption("pause", "yes");
        SetOption("keep-open", "yes");
        SetOption("idle", "yes");
        SetOption("osc", "no");
        SetOption("osd-level", "0");
        SetOption("input-default-bindings", "no");
        SetOption("input-vo-keyboard", "no");
        SetOption("hwdec", "auto-safe");
        SetOption("cache", "yes");
        SetOption("demuxer-readahead-secs", "4");

        int initErr = _lib.Initialize(_mpv);
        if (initErr < 0)
        {
            ThrowMpvError("mpv_initialize", initErr);
        }

        _lib.ObserveProperty(_mpv, TimePosUserdata, "time-pos", MpvFormat.Double);
        _lib.ObserveProperty(_mpv, PauseUserdata, "pause", MpvFormat.Flag);

        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "AutoDubber.LibMpv.Events"
        };
        _eventThread.Start();
    }

    private void SetOption(string name, string value)
    {
        int err = _lib.SetOptionString(_mpv, name, value);
        if (err < 0)
        {
            ThrowMpvError($"set_option({name}={value})", err);
        }
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            IntPtr eventPtr = _lib.WaitEvent(_mpv, 0.2);
            if (eventPtr == IntPtr.Zero)
            {
                continue;
            }

            MpvEvent ev = Marshal.PtrToStructure<MpvEvent>(eventPtr);
            switch (ev.EventId)
            {
                case MpvEventId.None:
                    break;

                case MpvEventId.Shutdown:
                    return;

                case MpvEventId.FileLoaded:
                    FileLoaded?.Invoke();
                    break;

                case MpvEventId.EndFile:
                    string? errText = ev.Error < 0 ? ReadMpvError(ev.Error) : null;
                    EndFile?.Invoke(errText);
                    break;

                case MpvEventId.PropertyChange:
                    HandlePropertyChange(ev);
                    break;
            }
        }
    }

    private void HandlePropertyChange(MpvEvent ev)
    {
        if (ev.Data == IntPtr.Zero)
        {
            return;
        }

        MpvEventProperty prop = Marshal.PtrToStructure<MpvEventProperty>(ev.Data);
        if (prop.Data == IntPtr.Zero)
        {
            return;
        }

        if (ev.ReplyUserdata == TimePosUserdata && prop.Format == MpvFormat.Double)
        {
            double seconds = Marshal.PtrToStructure<double>(prop.Data);
            if (double.IsFinite(seconds) && seconds >= 0)
            {
                PositionChanged?.Invoke(TimeSpan.FromSeconds(seconds));
            }
        }
        else if (ev.ReplyUserdata == PauseUserdata && prop.Format == MpvFormat.Flag)
        {
            int flag = Marshal.ReadInt32(prop.Data);
            PauseChanged?.Invoke(flag != 0);
        }
    }

    private string ReadMpvError(int code)
    {
        IntPtr ptr = _lib.ErrorString(code);
        return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? $"code {code}") : $"code {code}";
    }

    private void ThrowMpvError(string operation, int code) =>
        throw new InvalidOperationException($"libmpv {operation} failed: {ReadMpvError(code)} ({code})");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        IntPtr handle;
        lock (_sync)
        {
            handle = _mpv;
            _mpv = IntPtr.Zero;
        }

        if (handle != IntPtr.Zero)
        {
            _lib.Wakeup(handle);
            _eventThread?.Join(TimeSpan.FromSeconds(2));
            _lib.TerminateDestroy(handle);
        }

        _lib.Dispose();
    }
}
