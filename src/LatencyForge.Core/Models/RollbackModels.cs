namespace LatencyForge.Core.Models;

public enum RollbackState
{
    Prepared = 0,
    Applied = 1,
    PendingReboot = 2,
    Verified = 3,
    Committed = 4,
    RolledBack = 5
}

public sealed record RegistryValueSnapshot(
    string Hive,
    string SubKeyPath,
    string ValueName,
    string ValueKind,
    string? RawValueBase64,
    string? DisplayValue,
    bool ExistedBefore);

public sealed record RollbackOperation(
    string OperationId,
    string OperationType,
    string TargetIdentifier,
    string Description,
    RegistryValueSnapshot? BeforeRegistry,
    RegistryValueSnapshot? AfterRegistry,
    string? BeforePayloadJson,
    string? AfterPayloadJson,
    bool RequiresReboot,
    DateTimeOffset ExecutedAtUtc);

public sealed record RollbackTransaction(
    string TransactionId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string Title,
    string InitiatedBy,
    RollbackState State,
    IReadOnlyList<RollbackOperation> Operations,
    string? ErrorMessage);
