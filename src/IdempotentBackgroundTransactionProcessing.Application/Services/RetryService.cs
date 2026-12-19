using Microsoft.Extensions.Configuration;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class RetryService(IConfiguration configuration)
{
    public int MaxRetryAttempts { get; } = configuration.GetValue("TransactionProcessing:MaxRetryAttempts", 3);
    public int BaseDelayMilliseconds { get; } = configuration.GetValue("TransactionProcessing:RetryBaseDelayMilliseconds", 500);

    public bool IsExhausted(int retryCount) => retryCount > MaxRetryAttempts;

    public TimeSpan GetDelay(int retryCount) =>
        TimeSpan.FromMilliseconds(BaseDelayMilliseconds * Math.Pow(2, retryCount - 1));

    public void Validate()
    {
        if (MaxRetryAttempts < 0 || BaseDelayMilliseconds < 0)
            throw new InvalidOperationException("Retry configuration values cannot be negative.");
    }
}
