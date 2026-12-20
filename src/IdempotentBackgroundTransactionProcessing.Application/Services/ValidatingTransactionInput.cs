using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using Microsoft.Extensions.Logging;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class ValidatingTransactionInput(
    ITransactionInputAdapter adapter,
    TransactionValidationService validation,
    ILogger<ValidatingTransactionInput> logger) : ITransactionInput
{
    public Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken)
    {
        var validationError = validation.Validate(request);
        if (validationError is null) return adapter.SubmitAsync(request, cancellationToken);

        logger.LogWarning("Transaction rejected by validation. TransactionId: {TransactionId}; Reason: {Reason}", request.TransactionId, validationError);
        return Task.FromResult(new SubmissionResult(null, false, false, validationError, IsInvalid: true));
    }
}
