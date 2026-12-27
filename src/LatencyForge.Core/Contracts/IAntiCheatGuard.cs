using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IAntiCheatGuard
{
    AntiCheatAssessment AssessProcess(uint processId, string processName, string? executablePath = null);
    bool IsModeAllowed(AntiCheatAssessment assessment, ProcessScheduleMode requestedMode);
}
