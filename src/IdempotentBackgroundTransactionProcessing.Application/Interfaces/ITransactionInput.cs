using IdempotentBackgroundTransactionProcessing.DTOs;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionInput
{
    Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken);
}
