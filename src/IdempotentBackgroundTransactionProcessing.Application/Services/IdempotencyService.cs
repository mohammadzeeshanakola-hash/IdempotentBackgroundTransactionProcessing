using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class IdempotencyService
{
    public bool HasSameBusinessPayload(Transaction existing, TransactionRequestDto incoming) =>
        string.Equals(existing.TransactionId, incoming.TransactionId, StringComparison.Ordinal) &&
        string.Equals(existing.AccountId, incoming.AccountId, StringComparison.Ordinal) &&
        existing.TransactionType == incoming.TransactionType &&
        existing.Amount == incoming.Amount &&
        string.Equals(existing.Currency, incoming.Currency, StringComparison.OrdinalIgnoreCase) &&
        existing.SequenceNumber == incoming.SequenceNumber &&
        string.Equals(existing.OriginalTransactionId, incoming.OriginalTransactionId, StringComparison.Ordinal);
}
