using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class TransactionServiceInput(ITransactionService transactionService) : ITransactionInput
{
    public Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken) =>
        transactionService.SubmitAsync(request, cancellationToken);
}
