using IdempotentBackgroundTransactionProcessing.Models;

namespace IdempotentBackgroundTransactionProcessing.Interfaces;

public interface ITransientFailureSimulator
{
    bool ShouldFail(Transaction transaction);
}
