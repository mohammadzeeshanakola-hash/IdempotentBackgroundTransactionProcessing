using IdempotentBackgroundTransactionProcessing.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IdempotentBackgroundTransactionProcessing.BackgroundWorkers;

public sealed class TransactionBackgroundService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<TransactionBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollingMilliseconds = configuration.GetValue("TransactionProcessing:PollingIntervalMilliseconds", 500);
        if (pollingMilliseconds < 50) throw new InvalidOperationException("Polling interval must be at least 50 milliseconds.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<ITransactionProcessor>();
                await processor.ProcessAvailableAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (DbUpdateException exception)
            {
                logger.LogError(exception, "Database rejected a processing operation; pending work will be retried on the next poll.");
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Transaction processing cycle failed; the worker will continue after its polling delay.");
            }

            await Task.Delay(pollingMilliseconds, stoppingToken);
        }
    }
}
