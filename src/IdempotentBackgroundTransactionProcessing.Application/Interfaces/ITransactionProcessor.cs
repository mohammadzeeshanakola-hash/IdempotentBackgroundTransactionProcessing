namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionProcessor
{
    Task ProcessAvailableAsync(CancellationToken cancellationToken);
}
