using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AutoDubber.Desktop.Player;

/// <summary>
/// Managed wrapper over a native libmpv player instance bound to a native window handle (wid).
/// </summary>
public sealed class LibMpvPlayer : IDisposable
{
    private const ulong TimePosUserdata = 1;
    private const ulong PauseUserdata = 2;
    private const ulong MousePosUserdata = 3;
    private const ulong OsdDimUserdata = 4;

    private readonly LibMpvLibrary _lib;
    private readonly Lock _sync = new();
    private IntPtr _mpv;
    private Thread? _eventThread;
    private volatile bool _disposed;
    private volatile bool _wipeModeActive;
    private double _osdWidth;
    private double _osdMarginLeft;
    private double _osdMarginRight;
    private double _lastSplitSent = -1.0;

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
    public event Action<double>? WipeHoverSplitChanged;

    public void ConfigureVideoCompareWipe(bool enabled, double? aspectOverride = null, double splitX = 0.5)
    {
        if (enabled)
        {
            string shaderPath = EnsureVerticalWipeShaderFile();
            _wipeModeActive = true;
            _lastSplitSent = -1.0;
            TrySetProperty("glsl-shaders", shaderPath);
            SetWipeSplitPosition(splitX);
            if (aspectOverride is > 0.1)
            {
                TrySetProperty("video-aspect-override", aspectOverride.Value.ToString("0.######", CultureInfo.InvariantCulture));
            }
        }
        else
        {
            _wipeModeActive = false;
            _lastSplitSent = -1.0;
            TrySetProperty("glsl-shaders", string.Empty);
            TrySetProperty("video-aspect-override", "-2");
        }
    }

    public void SetWipeSplitPosition(double splitX)
    {
        double clamped = Math.Clamp(splitX, 0.0, 1.0);
        if (!_wipeModeActive)
        {
            return;
        }

        if (Math.Abs(clamped - _lastSplitSent) < 0.001)
        {
            return;
        }

        _lastSplitSent = clamped;
        TrySetProperty("glsl-shader-opts", string.Create(CultureInfo.InvariantCulture, $"split_x={clamped:0.####}"));
    }

    private bool TrySetProperty(string name, string value)
    {
        lock (_sync)
        {
            if (_disposed || _mpv == IntPtr.Zero)
            {
                return false;
            }

            return _lib.SetPropertyString(_mpv, name, value) >= 0;
        }
    }

    private static string EnsureVerticalWipeShaderFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "AutoDubber");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "vertical_wipe_v2.glsl");
        const string shaderSource = """
            //!PARAM split_x
            //!TYPE float
            //!MINIMUM 0.0
            //!MAXIMUM 1.0
            0.5

            //!HOOK MAIN
            //!BIND HOOKED
            //!DESC AutoDubber Vertical Split Wipe (Primary Left / Additional Right)
            //!HEIGHT HOOKED.h 2 /

            vec4 hook() {
                vec2 pos = HOOKED_pos;
                float distPx = abs(pos.x - split_x) * HOOKED_size.x;
                if (distPx <= 1.25) {
                    return vec4(1.0, 1.0, 1.0, 1.0);
                }
                float srcY = (pos.x < split_x) ? (pos.y * 0.5) : (0.5 + pos.y * 0.5);
                return HOOKED_tex(vec2(pos.x, srcY));
            }
            """;

        if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), shaderSource, StringComparison.Ordinal))
        {
            File.WriteAllText(path, shaderSource, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return path;
    }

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
            SetOption("vo", "gpu-next");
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
        _lib.ObserveProperty(_mpv, MousePosUserdata, "mouse-pos", MpvFormat.String);
        _lib.ObserveProperty(_mpv, OsdDimUserdata, "osd-dimensions", MpvFormat.String);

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
        else if (ev.ReplyUserdata == OsdDimUserdata && prop.Format == MpvFormat.String)
        {
            IntPtr strPtr = Marshal.ReadIntPtr(prop.Data);
            string? json = strPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(strPtr) : null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("w", out JsonElement wEl)) _osdWidth = wEl.GetDouble();
                    if (doc.RootElement.TryGetProperty("ml", out JsonElement mlEl)) _osdMarginLeft = mlEl.GetDouble();
                    if (doc.RootElement.TryGetProperty("mr", out JsonElement mrEl)) _osdMarginRight = mrEl.GetDouble();
                }
                catch
                {
                    // Best-effort parsing
                }
            }
        }
        else if (ev.ReplyUserdata == MousePosUserdata && prop.Format == MpvFormat.String && _wipeModeActive)
        {
            IntPtr strPtr = Marshal.ReadIntPtr(prop.Data);
            string? json = strPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(strPtr) : null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(json);
                    bool hover = doc.RootElement.TryGetProperty("hover", out JsonElement hEl) && hEl.GetBoolean();
                    if (hover && doc.RootElement.TryGetProperty("x", out JsonElement xEl) && _osdWidth > 1.0)
                    {
                        double normX = ComputeNormalizedVideoX(xEl.GetDouble(), _osdWidth);
                        SetWipeSplitPosition(normX);
                        WipeHoverSplitChanged?.Invoke(normX);
                    }
                }
                catch
                {
                    // Best-effort parsing
                }
            }
        }
    }

    public double ComputeNormalizedVideoX(double mouseX, double clientWidth)
    {
        if (clientWidth <= 1.0)
        {
            return 0.5;
        }

        double osdW = _osdWidth;
        if (osdW > 1.0)
        {
            double scaledX = mouseX * (osdW / clientWidth);
            double videoW = Math.Max(1.0, osdW - _osdMarginLeft - _osdMarginRight);
            return Math.Clamp((scaledX - _osdMarginLeft) / videoW, 0.0, 1.0);
        }

        return Math.Clamp(mouseX / clientWidth, 0.0, 1.0);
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
