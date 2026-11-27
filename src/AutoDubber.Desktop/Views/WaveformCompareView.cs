using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AutoDubber.Desktop.Views;

/// <summary>
/// Renders mirrored peak waveforms around the current master playhead
/// (top = primary reference audio, bottom = synced additional audio).
/// </summary>
public sealed class WaveformCompareView : Control
{
    public static readonly StyledProperty<float[]?> PrimaryPeaksProperty =
        AvaloniaProperty.Register<WaveformCompareView, float[]?>(nameof(PrimaryPeaks));

    public static readonly StyledProperty<float[]?> SecondaryPeaksProperty =
        AvaloniaProperty.Register<WaveformCompareView, float[]?>(nameof(SecondaryPeaks));

    public static readonly StyledProperty<double[]?> CutMarkerPositionsProperty =
        AvaloniaProperty.Register<WaveformCompareView, double[]?>(nameof(CutMarkerPositions));

    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#111318"));
    private static readonly IBrush PrimaryBrush = new SolidColorBrush(Color.FromArgb(220, 95, 165, 255));
    private static readonly IBrush SecondaryBrush = new SolidColorBrush(Color.FromArgb(220, 255, 160, 72));
    private static readonly Pen CenterAxisPen = new(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1);
    private static readonly Pen PlayheadPen = new(new SolidColorBrush(Color.FromArgb(200, 255, 90, 90)), 1.5);
    private static readonly Pen CutMarkerPen = new(new SolidColorBrush(Color.FromArgb(225, 255, 220, 80)), 1.5, new DashStyle([4, 3], 0));
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)), 1);

    static WaveformCompareView()
    {
        AffectsRender<WaveformCompareView>(PrimaryPeaksProperty, SecondaryPeaksProperty, CutMarkerPositionsProperty);
    }

    public float[]? PrimaryPeaks
    {
        get => GetValue(PrimaryPeaksProperty);
        set => SetValue(PrimaryPeaksProperty, value);
    }

    public float[]? SecondaryPeaks
    {
        get => GetValue(SecondaryPeaksProperty);
        set => SetValue(SecondaryPeaksProperty, value);
    }

    public double[]? CutMarkerPositions
    {
        get => GetValue(CutMarkerPositionsProperty);
        set => SetValue(CutMarkerPositionsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(Bounds.Size);
        if (bounds.Width <= 2 || bounds.Height <= 2)
        {
            return;
        }

        context.FillRectangle(BackgroundBrush, bounds);

        double midY = bounds.Height / 2.0;
        double halfHeight = Math.Max(4.0, midY - 4.0);

        // Subtle second ticks across the window (10 divisions for ±5s -> 1s per tick)
        for (int i = 1; i < 10; i++)
        {
            if (i == 5) continue;
            double x = bounds.Width * (i / 10.0);
            context.DrawLine(GridPen, new Point(x, 0), new Point(x, bounds.Height));
        }

        // Center horizontal baseline
        context.DrawLine(CenterAxisPen, new Point(0, midY), new Point(bounds.Width, midY));

        DrawPeaks(context, PrimaryPeaks, bounds.Width, midY, halfHeight, upward: true, PrimaryBrush);
        DrawPeaks(context, SecondaryPeaks, bounds.Width, midY, halfHeight, upward: false, SecondaryBrush);

        // Cut / splice boundary markers inside visible window
        if (CutMarkerPositions is { Length: > 0 } markers)
        {
            foreach (double norm in markers)
            {
                if (norm is >= 0.0 and <= 1.0)
                {
                    double x = bounds.Width * norm;
                    context.DrawLine(CutMarkerPen, new Point(x, 0), new Point(x, bounds.Height));
                }
            }
        }

        // Center playhead (T = current master position)
        double centerX = bounds.Width / 2.0;
        context.DrawLine(PlayheadPen, new Point(centerX, 0), new Point(centerX, bounds.Height));
    }

    private static void DrawPeaks(
        DrawingContext context,
        float[]? peaks,
        double width,
        double midY,
        double halfHeight,
        bool upward,
        IBrush brush)
    {
        if (peaks is null || peaks.Length == 0)
        {
            return;
        }

        double barWidth = width / peaks.Length;
        double drawWidth = Math.Max(1.0, barWidth - 0.5);

        for (int i = 0; i < peaks.Length; i++)
        {
            float amp = Math.Clamp(peaks[i], 0f, 1f);
            if (amp <= 0.005f)
            {
                continue;
            }

            double h = Math.Max(1.0, amp * halfHeight);
            double x = i * barWidth;
            double y = upward ? midY - h : midY;
            context.FillRectangle(brush, new Rect(x, y, drawWidth, h));
        }
    }
}
