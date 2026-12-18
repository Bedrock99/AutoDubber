using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using AutoDubber.Desktop.Player;

namespace AutoDubber.Desktop.Views;

/// <summary>
/// Avalonia NativeControlHost embedding a hardware-accelerated libmpv video surface via platform window handle (wid).
/// </summary>
public sealed class MpvVideoView : NativeControlHost
{
    private IntPtr _nativeHwnd;

    public LibMpvPlayer? Player { get; private set; }
    public string? InitializationError { get; private set; }

    public event Action<LibMpvPlayer>? PlayerReady;
    public event Action<string>? PlayerUnavailable;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle = base.CreateNativeControlCore(parent);
        _nativeHwnd = handle.Handle;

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
        _nativeHwnd = IntPtr.Zero;
        Player?.Dispose();
        Player = null;
        base.DestroyNativeControlCore(control);
    }

    public bool TryGetHoveredNormalizedX(out double normX)
    {
        normX = 0.5;
        if (!OperatingSystem.IsWindows() || _nativeHwnd == IntPtr.Zero || Player is null)
        {
            return false;
        }

        if (!GetCursorPos(out POINT screenPt))
        {
            return false;
        }

        IntPtr hwndAtCursor = WindowFromPoint(screenPt);
        if (hwndAtCursor != _nativeHwnd && !IsChild(_nativeHwnd, hwndAtCursor))
        {
            return false;
        }

        POINT clientPt = screenPt;
        if (!ScreenToClient(_nativeHwnd, ref clientPt) || !GetClientRect(_nativeHwnd, out RECT rect))
        {
            return false;
        }

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 1 || height <= 1 || clientPt.X < 0 || clientPt.Y < 0 || clientPt.X > width || clientPt.Y > height)
        {
            return false;
        }

        normX = Player.ComputeNormalizedVideoX(clientPt.X, width);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
}
