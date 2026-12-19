namespace IdempotentBackgroundTransactionProcessing.DTOs;

public sealed record TransactionSummaryDto(
    int TotalReceived,
    int TotalProcessed,
    int TotalDuplicates,
    int TotalFailed,
    int TotalRetries,
    int TotalPending);

public sealed record PendingTransactionDto(
    TransactionResponseDto Transaction,
    int ExpectedSequenceNumber,
    int? MissingSequenceNumber);
