using System.Collections.Concurrent;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.Extensions.Configuration;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class ConfiguredTransientFailureSimulator(IConfiguration configuration) : ITransientFailureSimulator
{
    private readonly ConcurrentDictionary<string, int> _remaining = new(
        configuration.GetSection("TransactionProcessing:SimulatedTransientFailures")
            .GetChildren()
            .Where(x => int.TryParse(x.Value, out _))
            .ToDictionary(x => x.Key, x => int.Parse(x.Value!, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal));

    public bool ShouldFail(Transaction transaction)
    {
        while (_remaining.TryGetValue(transaction.TransactionId, out var remaining) && remaining > 0)
        {
            if (_remaining.TryUpdate(transaction.TransactionId, remaining - 1, remaining)) return true;
        }
        return false;
    }
}
