namespace IdempotentBackgroundTransactionProcessing.Models;

public sealed class Transaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string TransactionId { get; set; }
    public required string RequestId { get; set; }
    public required string AccountId { get; set; }
    public TransactionType TransactionType { get; set; }
    public decimal Amount { get; set; }
    public required string Currency { get; set; }
    public int SequenceNumber { get; set; }
    public TransactionStatus Status { get; set; } = TransactionStatus.RECEIVED;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ProcessedAt { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? FailureReason { get; set; }
    public string? OriginalTransactionId { get; set; }
}
