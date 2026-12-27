using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IWindowsOptimizerService
{
    Task<IReadOnlyList<OptimizerTweakState>> GetTweaksAsync(CancellationToken ct = default);
    Task<RollbackTransaction> ApplyTweakAsync(string tweakId, bool enable, CancellationToken ct = default);
    Task<IReadOnlyList<PowerPlanSettingState>> GetPowerPlanSettingsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DriverAgeReport>> InspectDriverAgesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PreFlightCheckItem>> RunPreFlightChecksAsync(CancellationToken ct = default);
    IReadOnlyList<SnakeOilItem> GetSnakeOilCatalog();
}
