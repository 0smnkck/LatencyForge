using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IBrokerClient
{
    Task<bool> PingAsync(CancellationToken ct = default);
    Task<CpuTopologySnapshot> GetTopologyAsync(CancellationToken ct = default);
    Task<IReadOnlyList<PciDeviceIrqInfo>> ListPciDevicesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DriverToPciCandidate>> ResolveDriverToPciAsync(string driverImageName, CancellationToken ct = default);
    Task<RollbackTransaction> ApplyInterruptPolicyAsync(InterruptPolicyUpdateRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<ProcessInfoDto>> ListProcessesAsync(CancellationToken ct = default);
    Task ApplyProcessRuleAsync(ProcessRule rule, CancellationToken ct = default);
    Task<IReadOnlyList<OptimizerTweakState>> ListOptimizerTweaksAsync(CancellationToken ct = default);
    Task<RollbackTransaction> ApplyOptimizerTweakAsync(string tweakId, bool enable, CancellationToken ct = default);
    Task<IReadOnlyList<RollbackTransaction>> ListRollbackTransactionsAsync(CancellationToken ct = default);
    Task<RollbackTransaction> RollbackTransactionAsync(string transactionId, CancellationToken ct = default);
}
