using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface ICollectorClient
{
    Task<CollectorSelfHealth> GetHealthAsync(CancellationToken ct = default);
    Task<SessionSnapshot> GetLiveSnapshotAsync(CancellationToken ct = default);
    Task StartSessionAsync(uint? targetProcessId = null, string? targetProcessName = null, CancellationToken ct = default);
    Task<SessionSnapshot> StopSessionAsync(CancellationToken ct = default);
    Task<FlightRecorderBundle> CaptureFlightRecorderAsync(string? notes = null, CancellationToken ct = default);
    Task ResetCountersAsync(CancellationToken ct = default);
}
