using LatencyForge.Core.Clock;
using Xunit;

namespace LatencyForge.Tests;

public sealed class QpcClockTests
{
    [Fact]
    public void MicrosecondsRoundTrip_IsAccurateWithinOneTick()
    {
        Assert.True(QpcClock.Frequency > 0);

        double[] durationsUs = [0.0, 1.0, 50.0, 1_500.0, 16_666.667, 1_000_000.0, -250.0];
        double oneTickUs = 1_000_000.0 / QpcClock.Frequency;

        foreach (double us in durationsUs)
        {
            long qpc = QpcClock.MicrosecondsToQpc(us);
            double backUs = QpcClock.ToMicroseconds(qpc);
            Assert.InRange(Math.Abs(backUs - us), 0.0, oneTickUs + 0.01);
            Assert.Equal(backUs * 0.001, QpcClock.ToMilliseconds(qpc), precision: 9);
        }
    }

    [Fact]
    public void UtcQpcCalibrator_RoundTrip_IsSubMillisecondAccurate()
    {
        var calibrator = new UtcQpcCalibrator(TimeSpan.FromMinutes(1));
        (long anchorQpc, DateTimeOffset anchorUtc) = calibrator.GetAnchor();

        Assert.True(anchorQpc > 0);
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - anchorUtc).TotalSeconds) < 5.0);

        long futureQpc = anchorQpc + QpcClock.MicrosecondsToQpc(250_000.0); // +250 ms
        DateTimeOffset mappedUtc = calibrator.QpcToUtc(futureQpc);
        Assert.InRange(Math.Abs((mappedUtc - anchorUtc).TotalMilliseconds - 250.0), 0.0, 0.5);

        long backQpc = calibrator.UtcToQpc(mappedUtc);
        double roundTripErrorUs = Math.Abs(QpcClock.ToMicroseconds(backQpc - futureQpc));
        Assert.InRange(roundTripErrorUs, 0.0, 10.0);
    }

    [Fact]
    public void UtcQpcCalibrator_RejectsNonPositiveInterval_AndSupportsRecalibrate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UtcQpcCalibrator(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UtcQpcCalibrator(TimeSpan.FromMilliseconds(-10)));

        var calibrator = new UtcQpcCalibrator(TimeSpan.FromMinutes(5));
        (long q1, _) = calibrator.GetAnchor();
        Thread.Sleep(5);
        calibrator.Recalibrate();
        (long q2, _) = calibrator.GetAnchor();
        Assert.True(q2 >= q1);
    }
}
