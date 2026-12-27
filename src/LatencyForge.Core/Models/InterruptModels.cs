namespace LatencyForge.Core.Models;

public sealed record PciDeviceIrqInfo(
    string InstanceId,
    string FriendlyName,
    string DeviceClass,
    string? DriverServiceName,
    string? DriverImageName,
    string? PciLocation,
    bool MsiSupported,
    bool MsiEnabled,
    int MsiMessageLimit,
    int MaxMsiSupported,
    uint DevicePolicy,
    uint DevicePriority,
    ulong AffinityMask,
    IReadOnlyList<ushort> AssignedCpuIndices,
    bool RebootRequired);

public sealed record DriverToPciCandidate(
    string DriverImageName,
    string? DriverServiceName,
    string DeviceInstanceId,
    string DeviceFriendlyName,
    double ConfidenceScore,
    string MatchReason);

public sealed record InterruptPolicyUpdateRequest(
    string DeviceInstanceId,
    bool? EnableMsi,
    int? MsiMessageLimit,
    IReadOnlyList<ushort>? TargetCpuIndices,
    uint? DevicePriority,
    bool CreateRollbackEntry = true);
