using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface ITopologyService
{
    Task<CpuTopologySnapshot> GetTopologyAsync(bool forceRefresh = false, CancellationToken ct = default);
}
