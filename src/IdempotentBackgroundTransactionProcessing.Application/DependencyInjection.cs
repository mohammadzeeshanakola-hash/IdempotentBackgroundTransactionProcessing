using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IdempotentBackgroundTransactionProcessing.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<TransactionValidationService>();
        services.AddScoped<RetryService>();
        services.AddSingleton<IdempotencyService>();
        services.AddScoped<ITransactionService, TransactionService>();
        services.AddScoped<ITransactionInput, TransactionServiceInput>();
        services.AddScoped<ITransactionProcessor, TransactionProcessor>();
        return services;
    }
}
