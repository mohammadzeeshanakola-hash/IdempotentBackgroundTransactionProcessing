using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionSource
{
    Task<IReadOnlyList<Transaction>> GetReadyAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
