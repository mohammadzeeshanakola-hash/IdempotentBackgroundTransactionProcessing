namespace IdempotentBackgroundTransactionProcessing.Models;

public sealed class LedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string TransactionId { get; set; }
    public required string AccountId { get; set; }
    public decimal Amount { get; set; }
    public required string Currency { get; set; }
    public required string EntryType { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
