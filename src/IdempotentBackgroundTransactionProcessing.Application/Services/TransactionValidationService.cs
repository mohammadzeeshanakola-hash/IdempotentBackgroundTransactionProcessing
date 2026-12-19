using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class TransactionValidationService
{
    public string? Validate(TransactionRequestDto request) => TransactionRules.ValidateRequest(
        request.TransactionId,
        request.RequestId,
        request.AccountId,
        request.TransactionType,
        request.Amount,
        request.Currency,
        request.SequenceNumber,
        request.OriginalTransactionId);
}
