using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.EntityFrameworkCore;

namespace IdempotentBackgroundTransactionProcessing.Repositories;

public sealed class TransactionRepository(ApplicationDbContext db) : ITransactionRepository, ITransactionSource
{
    public Task<Transaction?> FindByTransactionIdAsync(string transactionId, CancellationToken cancellationToken) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(x => x.TransactionId == transactionId, cancellationToken);

    public Task<Transaction?> FindByRequestIdAsync(string requestId, CancellationToken cancellationToken) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, cancellationToken);

    public Task<Transaction?> FindBySequenceAsync(string accountId, int sequenceNumber, CancellationToken cancellationToken) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId && x.SequenceNumber == sequenceNumber, cancellationToken);

    public Task<Account?> GetAccountAsync(string accountId, CancellationToken cancellationToken) =>
        db.Accounts.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId, cancellationToken);

    public async Task<Transaction?> PersistSubmissionAsync(Transaction transaction, Account? newAccount, CancellationToken cancellationToken)
    {
        if (newAccount is not null) db.Accounts.Add(newAccount);
        db.Transactions.Add(transaction);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var byTransactionId = await FindByTransactionIdAsync(transaction.TransactionId, cancellationToken);
            var byRequestId = await FindByRequestIdAsync(transaction.RequestId, cancellationToken);
            var bySequence = await FindBySequenceAsync(transaction.AccountId, transaction.SequenceNumber, cancellationToken);
            var conflicting = byTransactionId ?? byRequestId ?? bySequence;
            if (conflicting is null) throw;
            return conflicting;
        }
    }

    public async Task RecordDuplicateAsync(DuplicateRequest duplicate, CancellationToken cancellationToken)
    {
        db.DuplicateRequests.Add(duplicate);
        await db.SaveChangesAsync(cancellationToken);
    }

    public Task<Transaction?> GetByTransactionIdAsync(string transactionId, CancellationToken cancellationToken) =>
        db.Transactions.AsNoTracking().SingleOrDefaultAsync(x => x.TransactionId == transactionId, cancellationToken);

    public async Task<IReadOnlyList<Transaction>> GetAllAsync(CancellationToken cancellationToken) =>
        await db.Transactions.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Transaction>> GetPendingAsync(CancellationToken cancellationToken) =>
        await db.Transactions.AsNoTracking()
            .Where(x => x.Status == TransactionStatus.RECEIVED || x.Status == TransactionStatus.PROCESSING || x.Status == TransactionStatus.RETRY_PENDING)
            .OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Transaction>> GetReadyAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Transactions
            .Where(x => x.Status == TransactionStatus.RECEIVED || x.Status == TransactionStatus.PROCESSING ||
                (x.Status == TransactionStatus.RETRY_PENDING && (x.NextAttemptAt == null || x.NextAttemptAt <= now)))
            .OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);

    public async Task<TransactionSummaryDto> GetSummaryAsync(CancellationToken cancellationToken)
    {
        var all = await db.Transactions.AsNoTracking().ToListAsync(cancellationToken);
        var duplicates = await db.DuplicateRequests.CountAsync(cancellationToken);
        return new TransactionSummaryDto(
            all.Count,
            all.Count(x => x.Status == TransactionStatus.PROCESSED),
            duplicates,
            all.Count(x => x.Status == TransactionStatus.FAILED),
            all.Sum(x => x.RetryCount),
            all.Count(x => x.Status is TransactionStatus.RECEIVED or TransactionStatus.PROCESSING or TransactionStatus.RETRY_PENDING));
    }

    public async Task<IReadOnlyList<DuplicateRequest>> GetDuplicatesAsync(CancellationToken cancellationToken) =>
        await db.DuplicateRequests.AsNoTracking().OrderBy(x => x.DetectedAt).ToListAsync(cancellationToken);
}
