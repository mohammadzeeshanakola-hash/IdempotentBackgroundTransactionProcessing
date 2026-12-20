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
        services.AddScoped<ITransactionInputAdapter, TransactionServiceInput>();
        services.AddScoped<ITransactionInput, ValidatingTransactionInput>();
        services.AddScoped<ITransactionProcessor, TransactionProcessor>();
        return services;
    }
}
