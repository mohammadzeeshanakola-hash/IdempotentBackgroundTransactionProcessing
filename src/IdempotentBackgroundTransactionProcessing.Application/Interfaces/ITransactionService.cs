using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public sealed record SubmissionResult(Transaction? Transaction, bool IsDuplicate, bool IsConflict, string? Message, bool IsInvalid = false);

public interface ITransactionService
{
    Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken);
    Task<Transaction?> GetAsync(string transactionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Transaction>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PendingTransactionDto>> GetPendingAsync(CancellationToken cancellationToken);
    Task<TransactionSummaryDto> GetSummaryAsync(CancellationToken cancellationToken);
}
