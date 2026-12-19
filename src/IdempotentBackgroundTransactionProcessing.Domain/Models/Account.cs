namespace IdempotentBackgroundTransactionProcessing.Models;

public sealed class Account
{
    public required string AccountId { get; set; }
    public decimal Balance { get; set; }
    public required string Currency { get; set; }
    public int NextSequenceNumber { get; set; }
}
