using LatencyForge.Collector.FlightRecorder;
using LatencyForge.Collector.Telemetry;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class BlackBoxRecorderTests
{
    [Fact]
    public void RecordFrameSample_RespectsThreshold_MaxOf2xMedianOrMedianPlus5ms()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"LF_BB_{Guid.NewGuid():N}");
        try
        {
            using var recorder = new BlackBoxRecorder(tempDir);
            recorder.Arm(dpcThresholdUs: 1500.0);

            long nowQpc = QpcClock.GetTimestamp();

            // Median = 4.0 ms -> threshold = max(8.0, 9.0) = 9.0 ms
            // Frame = 8.9 ms -> must NOT trigger
            var below = new FrameSample(1234, "game.exe", 1, "Hardware: Independent Flip", nowQpc, 8.9, 4.0, 4.0, 1.0, 8.9, false);
            recorder.RecordFrameSample(in below, medianFrameTimeMs: 4.0, recentDrivers: ["nvlddmkm.sys"]);
            Assert.Empty(recorder.GetRecentStutters());
            Assert.False(recorder.IsPostTriggerCapturing);

            // Frame = 9.5 ms -> exceeds 9.0 ms -> MUST trigger stutter + post-trigger capture
            var above = new FrameSample(1234, "game.exe", 1, "Hardware: Independent Flip", nowQpc + QpcClock.MicrosecondsToQpc(10_000), 9.5, 5.0, 5.0, 2.0, 9.5, false);
            recorder.RecordFrameSample(in above, medianFrameTimeMs: 4.0, recentDrivers: ["nvlddmkm.sys"]);
            var stutters = recorder.GetRecentStutters();
            Assert.Single(stutters);
            Assert.Equal("nvlddmkm.sys", stutters[0].CorrelatedDrivers[0]);
            Assert.True(recorder.IsPostTriggerCapturing);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RecordKernelSample_DpcAboveThreshold_TriggersCapture_AndManualTriggerBypassesCooldown()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"LF_BB_{Guid.NewGuid():N}");
        try
        {
            using var recorder = new BlackBoxRecorder(tempDir);
            recorder.Arm(dpcThresholdUs: 1500.0);

            long t0 = QpcClock.GetTimestamp();
            // Below threshold (1000 us) -> no trigger
            var okDpc = new RawKernelSample
            {
                Kind = KernelEventKind.Dpc,
                CpuIndex = 0,
                StartQpc = t0,
                EndQpc = t0 + QpcClock.MicrosecondsToQpc(1000.0)
            };
            recorder.RecordKernelSample(in okDpc, "ndis.sys");
            Assert.Empty(recorder.GetRecentStutters());

            // Above threshold (2200 us) -> triggers
            var badDpc = new RawKernelSample
            {
                Kind = KernelEventKind.Dpc,
                CpuIndex = 0,
                StartQpc = t0 + QpcClock.MicrosecondsToQpc(2000.0),
                EndQpc = t0 + QpcClock.MicrosecondsToQpc(4200.0)
            };
            recorder.RecordKernelSample(in badDpc, "ndis.sys");
            Assert.Single(recorder.GetRecentStutters());
            Assert.True(recorder.IsPostTriggerCapturing);

            // Manual trigger always returns a real TriggerId (not "skipped")
            BlackBoxTriggerInfo manual = recorder.TriggerManual("QA manual check");
            Assert.NotEqual("skipped", manual.TriggerId);
            Assert.Equal("Manual trigger", manual.Reason);
            Assert.False(string.IsNullOrWhiteSpace(manual.OutputPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
