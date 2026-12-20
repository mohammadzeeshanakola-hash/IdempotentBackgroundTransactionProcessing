using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class TransactionExecutionStore(
    ApplicationDbContext db,
    ITransientFailureSimulator failureSimulator,
    RetryService retryService,
    ILogger<TransactionExecutionStore> logger) : ITransactionExecutionStore
{
    public async Task<bool> ProcessOneAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var dbTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var transaction = await db.Transactions.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (transaction is null || transaction.Status is TransactionStatus.PROCESSED or TransactionStatus.FAILED or TransactionStatus.DUPLICATE)
        {
            await dbTransaction.RollbackAsync(cancellationToken);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (transaction.Status == TransactionStatus.RETRY_PENDING && transaction.NextAttemptAt > now)
        {
            await dbTransaction.RollbackAsync(cancellationToken);
            return false;
        }

        var account = await db.Accounts.SingleAsync(x => x.AccountId == transaction.AccountId, cancellationToken);
        if (transaction.SequenceNumber != account.NextSequenceNumber)
        {
            await dbTransaction.RollbackAsync(cancellationToken);
            if (transaction.SequenceNumber > account.NextSequenceNumber)
                logger.LogInformation("Transaction waiting for a missing sequence. TransactionId: {TransactionId}; ExpectedSequence: {ExpectedSequence}", transaction.TransactionId, account.NextSequenceNumber);
            return false;
        }

        transaction.Status = TransactionStatus.PROCESSING;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Transaction processing started. TransactionId: {TransactionId}", transaction.TransactionId);
        if (failureSimulator.ShouldFail(transaction))
        {
            transaction.RetryCount++;
            transaction.FailureReason = "Simulated transient processing failure.";
            if (retryService.IsExhausted(transaction.RetryCount))
            {
                transaction.Status = TransactionStatus.FAILED;
                transaction.ProcessedAt = now;
                account.NextSequenceNumber++;
                logger.LogError("Transaction failed after retry exhaustion. TransactionId: {TransactionId}; RetryCount: {RetryCount}", transaction.TransactionId, transaction.RetryCount);
            }
            else
            {
                var delay = retryService.GetDelay(transaction.RetryCount);
                transaction.Status = TransactionStatus.RETRY_PENDING;
                transaction.NextAttemptAt = now.Add(delay);
                logger.LogWarning("Transaction retry scheduled. TransactionId: {TransactionId}; RetryCount: {RetryCount}; DelayMilliseconds: {DelayMilliseconds}", transaction.TransactionId, transaction.RetryCount, delay.TotalMilliseconds);
            }
            await db.SaveChangesAsync(cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);
            return transaction.Status == TransactionStatus.FAILED;
        }

        var appliedAmount = transaction.Amount;
        var ledgerType = transaction.TransactionType.ToString();
        if (transaction.TransactionType == TransactionType.REVERSAL)
        {
            var original = await db.Transactions.SingleOrDefaultAsync(x => x.TransactionId == transaction.OriginalTransactionId, cancellationToken);
            var alreadyReversed = await db.Transactions.AnyAsync(x => x.OriginalTransactionId == transaction.OriginalTransactionId && x.Status == TransactionStatus.PROCESSED, cancellationToken);
            if (original is null || original.Status != TransactionStatus.PROCESSED || original.TransactionType == TransactionType.REVERSAL || alreadyReversed || original.AccountId != transaction.AccountId || original.Amount != transaction.Amount || original.Currency != transaction.Currency)
            {
                await FailBusinessRuleAsync(transaction, account, now, "Reversal must reference a processed, unreversed transaction with matching account, amount, and currency.", cancellationToken);
                await dbTransaction.CommitAsync(cancellationToken);
                return true;
            }
            appliedAmount = original.TransactionType == TransactionType.DEBIT ? transaction.Amount : -transaction.Amount;
            ledgerType = "REVERSAL";
        }
        else if (transaction.TransactionType == TransactionType.CREDIT)
        {
            appliedAmount = transaction.Amount;
        }
        else
        {
            appliedAmount = -transaction.Amount;
        }

        if (!string.Equals(account.Currency, transaction.Currency, StringComparison.OrdinalIgnoreCase) || account.Balance + appliedAmount < 0)
        {
            var reason = !string.Equals(account.Currency, transaction.Currency, StringComparison.OrdinalIgnoreCase)
                ? "Transaction currency does not match the account currency."
                : "Debit would result in a negative account balance.";
            await FailBusinessRuleAsync(transaction, account, now, reason, cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);
            return true;
        }

        account.Balance += appliedAmount;
        account.NextSequenceNumber++;
        transaction.Status = TransactionStatus.PROCESSED;
        transaction.ProcessedAt = now;
        transaction.NextAttemptAt = null;
        transaction.FailureReason = null;
        db.LedgerEntries.Add(new LedgerEntry
        {
            TransactionId = transaction.TransactionId,
            AccountId = transaction.AccountId,
            Amount = appliedAmount,
            Currency = transaction.Currency,
            EntryType = ledgerType
        });
        await db.SaveChangesAsync(cancellationToken);
        await dbTransaction.CommitAsync(cancellationToken);
        logger.LogInformation("Transaction processed. TransactionId: {TransactionId}; Status: {Status}", transaction.TransactionId, transaction.Status);
        return true;
    }

    private async Task FailBusinessRuleAsync(Transaction transaction, Account account, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        transaction.Status = TransactionStatus.FAILED;
        transaction.ProcessedAt = now;
        transaction.FailureReason = reason;
        account.NextSequenceNumber++;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogWarning("Transaction failed business processing. TransactionId: {TransactionId}; Reason: {Reason}", transaction.TransactionId, reason);
    }
}
