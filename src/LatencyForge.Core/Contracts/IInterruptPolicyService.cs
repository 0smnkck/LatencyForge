using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IInterruptPolicyService
{
    Task<IReadOnlyList<PciDeviceIrqInfo>> EnumeratePciDevicesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DriverToPciCandidate>> ResolveDriverToPciAsync(string driverImageName, CancellationToken ct = default);
    Task<RollbackTransaction> ApplyInterruptPolicyAsync(InterruptPolicyUpdateRequest request, CancellationToken ct = default);
}
