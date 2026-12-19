using IdempotentBackgroundTransactionProcessing.BackgroundWorkers;
using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Repositories;
using IdempotentBackgroundTransactionProcessing.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IdempotentBackgroundTransactionProcessing.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString));
        services.AddScoped<TransactionRepository>();
        services.AddScoped<ITransactionRepository>(provider => provider.GetRequiredService<TransactionRepository>());
        services.AddScoped<ITransactionSource>(provider => provider.GetRequiredService<TransactionRepository>());
        services.AddScoped<ITransactionExecutionStore, TransactionExecutionStore>();
        services.AddSingleton<ITransientFailureSimulator, ConfiguredTransientFailureSimulator>();
        services.AddHostedService<TransactionBackgroundService>();
        return services;
    }
}
