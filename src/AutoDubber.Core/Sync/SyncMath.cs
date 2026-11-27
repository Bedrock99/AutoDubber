using AutoDubber.Core.Models;

namespace AutoDubber.Core.Sync;

/// <summary>
/// Pure mathematical helpers for offset, speed/stretch conversion, preview seeking, and 2-point calibration.
/// </summary>
public static class SyncMath
{
    public const double NtscFilmFps = 24000.0 / 1001.0;
    public const double Film24Fps = 24.0;
    public const double Pal25Fps = 25.0;

    /// <summary>
    /// Stretch factor to slow 25 fps PAL audio/subtitles down to 23.976 fps NTSC.
    /// </summary>
    public static double Pal25ToNtsc23976Factor => Pal25Fps / NtscFilmFps;

    /// <summary>
    /// Stretch factor to speed 23.976 fps NTSC audio/subtitles up to 25 fps PAL.
    /// </summary>
    public static double Ntsc23976ToPal25Factor => NtscFilmFps / Pal25Fps;

    /// <summary>
    /// Stretch factor to slow 25 fps PAL down to 24 fps.
    /// </summary>
    public static double Pal25ToFilm24Factor => Pal25Fps / Film24Fps;

    /// <summary>
    /// Stretch factor to slow 24 fps down to 23.976 fps NTSC.
    /// </summary>
    public static double Film24ToNtsc23976Factor => Film24Fps / NtscFilmFps;

    /// <summary>
    /// Converts a timestamp on the additional source timeline into the master video timeline,
    /// accounting for piecewise cut segments when present.
    /// </summary>
    public static TimeSpan ToMasterTime(TimeSpan sourceTime, SyncSettings sync)
    {
        ArgumentNullException.ThrowIfNull(sync);
        ValidateStretchFactor(sync.StretchFactor);

        if (!sync.HasCuts)
        {
            double masterSeconds = sourceTime.TotalSeconds * sync.StretchFactor + (sync.OffsetMs / 1000.0);
            return TimeSpan.FromSeconds(masterSeconds);
        }

        IReadOnlyList<SyncSegment> segments = sync.GetSegments();
        SyncSegment chosen = segments[0];

        foreach (SyncSegment seg in segments)
        {
            double segSourceStartSec = (seg.MasterStart.TotalSeconds - (seg.OffsetMs / 1000.0)) / sync.StretchFactor;
            if (sourceTime.TotalSeconds >= segSourceStartSec)
            {
                chosen = seg;
            }
            else
            {
                break;
            }
        }

        double mappedSec = sourceTime.TotalSeconds * sync.StretchFactor + (chosen.OffsetMs / 1000.0);
        if (chosen.MasterStart > TimeSpan.Zero && mappedSec < chosen.MasterStart.TotalSeconds)
        {
            mappedSec = chosen.MasterStart.TotalSeconds;
        }

        return TimeSpan.FromSeconds(mappedSec);
    }

    /// <summary>
    /// Converts a master video timestamp into the corresponding seek timestamp on the additional source:
    /// t_src = (T - Offset(T)) / StretchFactor.
    /// </summary>
    public static TimeSpan ToSourceTime(TimeSpan masterTime, SyncSettings sync)
    {
        ArgumentNullException.ThrowIfNull(sync);
        ValidateStretchFactor(sync.StretchFactor);

        double offsetMs = sync.GetEffectiveOffsetMsAt(masterTime);
        double sourceSeconds = (masterTime.TotalSeconds - (offsetMs / 1000.0)) / sync.StretchFactor;
        return TimeSpan.FromSeconds(sourceSeconds);
    }

    /// <summary>
    /// Calculates the stretch factor required to map a source running at <paramref name="sourceFps"/>
    /// onto a master video running at <paramref name="targetFps"/>.
    /// </summary>
    public static double FromFpsConversion(double sourceFps, double targetFps)
    {
        if (sourceFps <= 0 || !double.IsFinite(sourceFps))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceFps), "Source FPS must be positive and finite.");
        }

        if (targetFps <= 0 || !double.IsFinite(targetFps))
        {
            throw new ArgumentOutOfRangeException(nameof(targetFps), "Target FPS must be positive and finite.");
        }

        return sourceFps / targetFps;
    }

    /// <summary>
    /// Computes exact <see cref="SyncSettings"/> from two matched points near the start and end of the media.
    /// </summary>
    public static SyncSettings FromTwoPointCalibration(
        TimeSpan masterPoint1,
        TimeSpan sourcePoint1,
        TimeSpan masterPoint2,
        TimeSpan sourcePoint2,
        StretchMode stretchMode = StretchMode.SpeedAndPitch)
    {
        double dtMaster = (masterPoint2 - masterPoint1).TotalSeconds;
        double dtSource = (sourcePoint2 - sourcePoint1).TotalSeconds;

        if (dtSource <= 0)
        {
            throw new ArgumentException("Source point 2 must be strictly greater than source point 1.", nameof(sourcePoint2));
        }

        if (dtMaster <= 0)
        {
            throw new ArgumentException("Master point 2 must be strictly greater than master point 1.", nameof(masterPoint2));
        }

        double stretch = dtMaster / dtSource;
        double offsetSeconds = masterPoint1.TotalSeconds - (sourcePoint1.TotalSeconds * stretch);

        return new SyncSettings(
            OffsetMs: offsetSeconds * 1000.0,
            StretchFactor: stretch,
            StretchMode: stretchMode);
    }

    public static void ValidateStretchFactor(double stretchFactor)
    {
        if (stretchFactor <= 0 || !double.IsFinite(stretchFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(stretchFactor), "StretchFactor must be strictly positive and finite.");
        }
    }
}
