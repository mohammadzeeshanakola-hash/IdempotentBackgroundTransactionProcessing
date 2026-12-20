using IdempotentBackgroundTransactionProcessing.DTOs;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionInputAdapter
{
    Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken);
}
