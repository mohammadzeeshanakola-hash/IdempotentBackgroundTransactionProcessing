namespace IdempotentBackgroundTransactionProcessing.Models;

public sealed class DuplicateRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string IncomingTransactionId { get; set; }
    public required string IncomingRequestId { get; set; }
    public required string OriginalTransactionId { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset DetectedAt { get; set; } = DateTimeOffset.UtcNow;
}
