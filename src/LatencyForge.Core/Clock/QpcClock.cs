using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace LatencyForge.Core.Clock;

/// <summary>
/// High-resolution QueryPerformanceCounter (QPC) clock helpers.
/// </summary>
public static class QpcClock
{
    private static readonly double MicrosecondsPerTick = 1_000_000.0 / Stopwatch.Frequency;
    private static readonly double TicksPerMicrosecond = Stopwatch.Frequency / 1_000_000.0;

    /// <summary>
    /// QPC ticks per second.
    /// </summary>
    public static long Frequency => Stopwatch.Frequency;

    /// <summary>
    /// Reads the current monotonic QPC timestamp.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long GetTimestamp() => Stopwatch.GetTimestamp();

    /// <summary>
    /// Converts a signed QPC tick delta to microseconds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToMicroseconds(long qpcDelta) => qpcDelta * MicrosecondsPerTick;

    /// <summary>
    /// Converts a signed QPC tick delta to milliseconds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToMilliseconds(long qpcDelta) => qpcDelta * MicrosecondsPerTick * 0.001;

    /// <summary>
    /// Converts a duration in microseconds to the nearest QPC tick count.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MicrosecondsToQpc(double us) => (long)Math.Round(us * TicksPerMicrosecond);
}

/// <summary>
/// Thread-safe mapping between UTC wall-clock timestamps and monotonic QPC ticks with periodic recalibration.
/// </summary>
public sealed class UtcQpcCalibrator
{
    private readonly long _recalibrationIntervalQpc;
    private CalibrationAnchor _anchor;

    public UtcQpcCalibrator(TimeSpan? recalibrationInterval = null)
    {
        TimeSpan interval = recalibrationInterval ?? TimeSpan.FromSeconds(30);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(recalibrationInterval), "Recalibration interval must be positive.");
        }

        _recalibrationIntervalQpc = QpcClock.MicrosecondsToQpc(interval.TotalMicroseconds);
        _anchor = CaptureAnchor();
    }

    public (long AnchorQpc, DateTimeOffset AnchorUtc) GetAnchor()
    {
        CalibrationAnchor anchor = EnsureFresh();
        return (anchor.Qpc, new DateTimeOffset(anchor.UtcTicks, TimeSpan.Zero));
    }

    public void Recalibrate()
    {
        Volatile.Write(ref _anchor, CaptureAnchor());
    }

    public DateTimeOffset QpcToUtc(long qpcTimestamp)
    {
        CalibrationAnchor anchor = EnsureFresh();
        double deltaUs = QpcClock.ToMicroseconds(qpcTimestamp - anchor.Qpc);
        long deltaDotNetTicks = (long)Math.Round(deltaUs * 10.0); // 100 ns per .NET tick
        long utcTicks = Math.Clamp(anchor.UtcTicks + deltaDotNetTicks, DateTimeOffset.MinValue.Ticks, DateTimeOffset.MaxValue.Ticks);
        return new DateTimeOffset(utcTicks, TimeSpan.Zero);
    }

    public long UtcToQpc(DateTimeOffset utcTimestamp)
    {
        CalibrationAnchor anchor = EnsureFresh();
        long deltaDotNetTicks = utcTimestamp.UtcTicks - anchor.UtcTicks;
        double deltaUs = deltaDotNetTicks / 10.0;
        return anchor.Qpc + QpcClock.MicrosecondsToQpc(deltaUs);
    }

    private CalibrationAnchor EnsureFresh()
    {
        CalibrationAnchor current = Volatile.Read(ref _anchor);
        long nowQpc = QpcClock.GetTimestamp();
        if (nowQpc - current.Qpc >= _recalibrationIntervalQpc)
        {
            CalibrationAnchor updated = CaptureAnchor();
            Volatile.Write(ref _anchor, updated);
            return updated;
        }

        return current;
    }

    private static CalibrationAnchor CaptureAnchor()
    {
        // Bracket UtcNow with QPC reads and take the midpoint to minimize read skew.
        long qpcBefore = QpcClock.GetTimestamp();
        long utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        long qpcAfter = QpcClock.GetTimestamp();
        long qpcMid = qpcBefore + ((qpcAfter - qpcBefore) >> 1);
        return new CalibrationAnchor(qpcMid, utcTicks);
    }

    private sealed class CalibrationAnchor(long qpc, long utcTicks)
    {
        public long Qpc { get; } = qpc;
        public long UtcTicks { get; } = utcTicks;
    }
}
