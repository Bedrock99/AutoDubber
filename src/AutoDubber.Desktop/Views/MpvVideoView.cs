using Avalonia.Controls;
using Avalonia.Platform;
using AutoDubber.Desktop.Player;

namespace AutoDubber.Desktop.Views;

/// <summary>
/// Avalonia NativeControlHost embedding a hardware-accelerated libmpv video surface via platform window handle (wid).
/// </summary>
public sealed class MpvVideoView : NativeControlHost
{
    public LibMpvPlayer? Player { get; private set; }
    public string? InitializationError { get; private set; }

    public event Action<LibMpvPlayer>? PlayerReady;
    public event Action<string>? PlayerUnavailable;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle = base.CreateNativeControlCore(parent);

        try
        {
            var player = new LibMpvPlayer(handle.Handle);
            Player = player;
            InitializationError = null;
            PlayerReady?.Invoke(player);
        }
        catch (Exception ex)
        {
            InitializationError = ex.Message;
            PlayerUnavailable?.Invoke(ex.Message);
        }

        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Player?.Dispose();
        Player = null;
        base.DestroyNativeControlCore(control);
    }
}
