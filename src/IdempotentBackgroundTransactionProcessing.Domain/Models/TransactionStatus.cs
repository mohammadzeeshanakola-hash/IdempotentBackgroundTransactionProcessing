namespace IdempotentBackgroundTransactionProcessing.Models;

public enum TransactionStatus
{
    RECEIVED,
    PROCESSING,
    PROCESSED,
    DUPLICATE,
    FAILED,
    RETRY_PENDING
}
