using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.DTOs;

public sealed record TransactionResponseDto(
    string TransactionId,
    string RequestId,
    string AccountId,
    TransactionType TransactionType,
    decimal Amount,
    string Currency,
    int SequenceNumber,
    TransactionStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ProcessedAt,
    int RetryCount,
    string? FailureReason);
