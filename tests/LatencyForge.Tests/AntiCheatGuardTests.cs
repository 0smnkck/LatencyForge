using LatencyForge.Broker.Safety;
using LatencyForge.Core.Models;
using Xunit;

namespace LatencyForge.Tests;

public sealed class AntiCheatGuardTests
{
    private readonly AntiCheatGuard _guard = new();

    [Theory]
    [InlineData("vgk")]
    [InlineData("vgk.exe")]
    [InlineData("vgc")]
    [InlineData("vgc.exe")]
    [InlineData("VALORANT-Win64-Shipping.exe")]
    [InlineData("EasyAntiCheat_EOS.exe")]
    [InlineData("BEService.exe")]
    [InlineData("FACEITService.exe")]
    [InlineData("csrss.exe")]
    [InlineData("lsass.exe")]
    [InlineData("dwm.exe")]
    [InlineData("audiodg.exe")]
    public void AssessProcess_HardBlockedAntiCheatAndCriticalProcesses_AlwaysBlockedWithoutOpeningHandle(string processName)
    {
        // Use a dummy non-existent PID (999999) so we verify hard-block triggers BEFORE any OpenProcess call.
        AntiCheatAssessment assessment = _guard.AssessProcess(999_999, processName);

        Assert.True(assessment.IsProtected);
        Assert.Equal("Critical", assessment.RiskLevel);
        Assert.Empty(assessment.AllowedModes);
        Assert.NotEmpty(assessment.DetectedAntiCheats);
        Assert.False(string.IsNullOrWhiteSpace(assessment.BlockedReason));

        Assert.False(_guard.IsModeAllowed(assessment, ProcessScheduleMode.CpuSets));
        Assert.False(_guard.IsModeAllowed(assessment, ProcessScheduleMode.EcoQoS));
        Assert.False(_guard.IsModeAllowed(assessment, ProcessScheduleMode.HardAffinity));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(4u)]
    public void AssessProcess_SystemPids_AlwaysBlocked(uint pid)
    {
        AntiCheatAssessment assessment = _guard.AssessProcess(pid, "anything.exe");
        Assert.True(assessment.IsProtected);
        Assert.Equal("Critical", assessment.RiskLevel);
    }

    [Fact]
    public void AssessProcess_AntiCheatExecutablePath_AlwaysBlocked()
    {
        AntiCheatAssessment assessment = _guard.AssessProcess(
            999_999,
            "helper.exe",
            @"C:\Program Files\Riot Vanguard\helper.exe");

        Assert.True(assessment.IsProtected);
        Assert.Equal("Critical", assessment.RiskLevel);
    }

    [Fact]
    public void AssessProcess_CurrentUnprotectedTestProcess_IsAllowed()
    {
        uint myPid = (uint)Environment.ProcessId;
        AntiCheatAssessment assessment = _guard.AssessProcess(myPid, "testhost.exe");

        Assert.False(assessment.IsProtected);
        Assert.True(_guard.IsModeAllowed(assessment, ProcessScheduleMode.CpuSets));
        Assert.True(_guard.IsModeAllowed(assessment, ProcessScheduleMode.EcoQoS));
    }
}
