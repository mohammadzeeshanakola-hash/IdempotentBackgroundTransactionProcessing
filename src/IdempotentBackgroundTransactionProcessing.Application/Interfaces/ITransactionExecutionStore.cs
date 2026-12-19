namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransactionExecutionStore
{
    Task<bool> ProcessOneAsync(Guid transactionId, CancellationToken cancellationToken);
}
