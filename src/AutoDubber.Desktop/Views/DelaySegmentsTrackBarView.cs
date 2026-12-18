using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AutoDubber.Desktop.Views;

/// <summary>
/// Immutable visual descriptor for a single delay segment on the playback trackbar.
/// </summary>
public sealed record DelayTimelineBarSegment(
    int SegmentNumber,
    double StartSeconds,
    double EndSeconds,
    double OffsetMs,
    IBrush Brush,
    bool IsSelected,
    string TooltipText);

/// <summary>
/// Renders color-coded regions aligned below the playback trackbar to visualize active delay segments.
/// </summary>
public sealed class DelaySegmentsTrackBarView : Control
{
    public static readonly StyledProperty<IReadOnlyList<DelayTimelineBarSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<DelaySegmentsTrackBarView, IReadOnlyList<DelayTimelineBarSegment>?>(nameof(Segments));

    public static readonly StyledProperty<double> DurationSecondsProperty =
        AvaloniaProperty.Register<DelaySegmentsTrackBarView, double>(nameof(DurationSeconds));

    public static readonly StyledProperty<double> CurrentSecondsProperty =
        AvaloniaProperty.Register<DelaySegmentsTrackBarView, double>(nameof(CurrentSeconds));

    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#12141A"));
    private static readonly Pen BorderPen = new(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), 1);
    private static readonly Pen DividerPen = new(new SolidColorBrush(Color.Parse("#18191E")), 1.2);
    private static readonly Pen SelectedHighlightPen = new(new SolidColorBrush(Color.FromArgb(165, 255, 255, 255)), 1.2);
    private static readonly Pen ActivePlaybackBorderPen = new(Brushes.White, 1.8);

    static DelaySegmentsTrackBarView()
    {
        AffectsRender<DelaySegmentsTrackBarView>(SegmentsProperty, DurationSecondsProperty, CurrentSecondsProperty);
    }

    public IReadOnlyList<DelayTimelineBarSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public double DurationSeconds
    {
        get => GetValue(DurationSecondsProperty);
        set => SetValue(DurationSecondsProperty, value);
    }

    public double CurrentSeconds
    {
        get => GetValue(CurrentSecondsProperty);
        set => SetValue(CurrentSecondsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(Bounds.Size);
        if (bounds.Width <= 2 || bounds.Height <= 2)
        {
            return;
        }

        var roundedBounds = new RoundedRect(bounds, 3.0);
        context.DrawRectangle(BackgroundBrush, BorderPen, roundedBounds);

        IReadOnlyList<DelayTimelineBarSegment>? segments = Segments;
        double duration = DurationSeconds;
        if (segments is null || segments.Count == 0 || duration <= 0.0 || !double.IsFinite(duration))
        {
            return;
        }

        using DrawingContext.PushedState _ = context.PushClip(roundedBounds);

        double currentSec = CurrentSeconds;
        int activeIdx = -1;
        if (double.IsFinite(currentSec) && currentSec >= 0.0)
        {
            for (int i = 0; i < segments.Count; i++)
            {
                if (currentSec >= segments[i].StartSeconds)
                {
                    activeIdx = i;
                }
                else
                {
                    break;
                }
            }
        }

        Rect? activeRect = null;

        for (int i = 0; i < segments.Count; i++)
        {
            DelayTimelineBarSegment seg = segments[i];
            double normStart = Math.Clamp(seg.StartSeconds / duration, 0.0, 1.0);
            double normEnd = Math.Clamp(seg.EndSeconds / duration, normStart, 1.0);
            double x0 = normStart * bounds.Width;
            double width = Math.Max(2.0, (normEnd - normStart) * bounds.Width);
            if (x0 + width > bounds.Width)
            {
                width = Math.Max(1.0, bounds.Width - x0);
            }

            var segRect = new Rect(x0, 0, width, bounds.Height);
            context.FillRectangle(seg.Brush, segRect);

            if (i == activeIdx)
            {
                activeRect = segRect;
            }
            else if (seg.IsSelected && segments.Count > 1)
            {
                context.DrawLine(SelectedHighlightPen, new Point(x0, 0.75), new Point(x0 + width, 0.75));
            }

            if (i > 0 && x0 > 1.0 && x0 < bounds.Width - 1.0)
            {
                context.DrawLine(DividerPen, new Point(x0, 0), new Point(x0, bounds.Height));
            }
        }

        if (activeRect is { } active)
        {
            Rect frame = active.Width >= 4.0 && active.Height >= 4.0 ? active.Deflate(0.75) : active;
            context.DrawRectangle(null, ActivePlaybackBorderPen, frame);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        IReadOnlyList<DelayTimelineBarSegment>? segments = Segments;
        double duration = DurationSeconds;
        if (segments is null || segments.Count == 0 || duration <= 0.0 || Bounds.Width <= 1.0)
        {
            ToolTip.SetTip(this, null);
            return;
        }

        Point pt = e.GetPosition(this);
        double sec = Math.Clamp(pt.X / Bounds.Width, 0.0, 1.0) * duration;
        DelayTimelineBarSegment? hit = null;
        foreach (DelayTimelineBarSegment seg in segments)
        {
            if (sec >= seg.StartSeconds)
            {
                hit = seg;
            }
            else
            {
                break;
            }
        }

        ToolTip.SetTip(this, hit?.TooltipText);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetTip(this, null);
    }
}
