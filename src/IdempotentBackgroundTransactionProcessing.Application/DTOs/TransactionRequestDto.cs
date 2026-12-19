using System.ComponentModel.DataAnnotations;
using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.DTOs;

public sealed class TransactionRequestDto
{
    [Required, StringLength(100, MinimumLength = 1)]
    public string TransactionId { get; init; } = string.Empty;

    [Required, StringLength(100, MinimumLength = 1)]
    public string RequestId { get; init; } = string.Empty;

    [Required, StringLength(100, MinimumLength = 1)]
    public string AccountId { get; init; } = string.Empty;

    [Required]
    public TransactionType? TransactionType { get; init; }
    public decimal Amount { get; init; }

    [Required, StringLength(3, MinimumLength = 3)]
    public string Currency { get; init; } = string.Empty;

    public int SequenceNumber { get; init; }
    public string? OriginalTransactionId { get; init; }
}
