using AutoDubber.Core.Models;
using AutoDubber.Core.Sync;

namespace AutoDubber.Core.Tests;

public sealed class SyncMathTests
{
    [Fact]
    public void ToMasterTime_And_ToSourceTime_RoundTrip()
    {
        var sync = new SyncSettings(OffsetMs: 420.5, StretchFactor: SyncMath.Pal25ToNtsc23976Factor);
        TimeSpan sourceTime = TimeSpan.FromMinutes(18);

        TimeSpan masterTime = SyncMath.ToMasterTime(sourceTime, sync);
        TimeSpan roundTrip = SyncMath.ToSourceTime(masterTime, sync);

        Assert.InRange(Math.Abs((roundTrip - sourceTime).TotalMilliseconds), 0, 0.001);
    }

    [Fact]
    public void ToSourceTime_HandlesNegativeMasterResult_BeforeSourceStarts()
    {
        var sync = new SyncSettings(OffsetMs: 5000, StretchFactor: 1.0);
        TimeSpan sourceTime = SyncMath.ToSourceTime(TimeSpan.FromSeconds(2), sync);

        Assert.Equal(-3.0, sourceTime.TotalSeconds, precision: 6);
    }

    [Fact]
    public void FromFpsConversion_PalToNtsc_MatchesPreset()
    {
        double factor = SyncMath.FromFpsConversion(25.0, 24000.0 / 1001.0);
        Assert.Equal(SyncMath.Pal25ToNtsc23976Factor, factor, precision: 10);
        Assert.Equal(1.0427083333, factor, precision: 6);
    }

    [Fact]
    public void FromTwoPointCalibration_ComputesExactOffsetAndStretch()
    {
        // True mapping: T = t_src * 1.04 + 1.5s
        TimeSpan src1 = TimeSpan.FromSeconds(10);
        TimeSpan src2 = TimeSpan.FromSeconds(1010);
        TimeSpan master1 = TimeSpan.FromSeconds(10 * 1.04 + 1.5);
        TimeSpan master2 = TimeSpan.FromSeconds(1010 * 1.04 + 1.5);

        SyncSettings calibrated = SyncMath.FromTwoPointCalibration(master1, src1, master2, src2, StretchMode.PreservePitch);

        Assert.Equal(1.04, calibrated.StretchFactor, precision: 9);
        Assert.Equal(1500.0, calibrated.OffsetMs, precision: 6);
        Assert.Equal(StretchMode.PreservePitch, calibrated.StretchMode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ValidateStretchFactor_ThrowsForNonPositiveOrNonFinite(double invalid)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SyncMath.ValidateStretchFactor(invalid));
    }
}
