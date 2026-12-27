using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IRootCauseCorrelator
{
    IReadOnlyList<RootCauseFinding> Analyze(
        SessionSnapshot snapshot,
        CpuTopologySnapshot? topology = null,
        IReadOnlyList<PciDeviceIrqInfo>? pciDevices = null);
}
