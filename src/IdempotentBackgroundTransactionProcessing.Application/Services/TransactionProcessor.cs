using IdempotentBackgroundTransactionProcessing.Interfaces;
using Microsoft.Extensions.Logging;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class TransactionProcessor(
    ITransactionSource transactionSource,
    ITransactionExecutionStore executionStore,
    RetryService retryService,
    ILogger<TransactionProcessor> logger) : ITransactionProcessor
{
    public async Task ProcessAvailableAsync(CancellationToken cancellationToken)
    {
        retryService.Validate();
        while (true)
        {
            var candidates = await transactionSource.GetReadyAsync(DateTimeOffset.UtcNow, cancellationToken);
            var progressed = false;
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await executionStore.ProcessOneAsync(candidate.Id, cancellationToken)) progressed = true;
            }

            logger.LogDebug("Transaction processing cycle completed. Progressed: {Progressed}; Candidates: {CandidateCount}", progressed, candidates.Count);
            if (!progressed) return;
        }
    }
}
