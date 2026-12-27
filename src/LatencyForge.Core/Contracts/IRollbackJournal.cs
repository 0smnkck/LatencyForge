using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IRollbackJournal
{
    Task<RollbackTransaction> BeginTransactionAsync(string title, string initiatedBy, CancellationToken ct = default);
    Task<RollbackTransaction> RecordOperationAsync(string transactionId, RollbackOperation operation, CancellationToken ct = default);
    Task<RollbackTransaction> TransitionStateAsync(string transactionId, RollbackState newState, string? errorMessage = null, CancellationToken ct = default);
    Task<RollbackTransaction?> GetTransactionAsync(string transactionId, CancellationToken ct = default);
    Task<IReadOnlyList<RollbackTransaction>> ListTransactionsAsync(CancellationToken ct = default);
    Task<RollbackTransaction> RollbackAsync(string transactionId, CancellationToken ct = default);
}
