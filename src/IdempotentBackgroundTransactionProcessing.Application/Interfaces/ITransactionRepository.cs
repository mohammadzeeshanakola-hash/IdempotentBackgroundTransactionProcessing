using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionRepository
{
    Task<Transaction?> FindByTransactionIdAsync(string transactionId, CancellationToken cancellationToken);
    Task<Transaction?> FindByRequestIdAsync(string requestId, CancellationToken cancellationToken);
    Task<Transaction?> FindBySequenceAsync(string accountId, int sequenceNumber, CancellationToken cancellationToken);
    Task<Account?> GetAccountAsync(string accountId, CancellationToken cancellationToken);
    Task<Transaction?> PersistSubmissionAsync(Transaction transaction, Account? newAccount, CancellationToken cancellationToken);
    Task RecordDuplicateAsync(DuplicateRequest duplicate, CancellationToken cancellationToken);
    Task<Transaction?> GetByTransactionIdAsync(string transactionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Transaction>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Transaction>> GetPendingAsync(CancellationToken cancellationToken);
    Task<TransactionSummaryDto> GetSummaryAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<DuplicateRequest>> GetDuplicatesAsync(CancellationToken cancellationToken);
}
