using IdempotentBackgroundTransactionProcessing.Controllers;
using IdempotentBackgroundTransactionProcessing.Application;
using IdempotentBackgroundTransactionProcessing.BackgroundWorkers;
using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using IdempotentBackgroundTransactionProcessing.Repositories;
using IdempotentBackgroundTransactionProcessing.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace IdempotentBackgroundTransactionProcessing.Tests;

public sealed class TransactionProcessingTests
{
    [Fact]
    public async Task Processes_credit_and_debit_once_and_preserves_ledger_idempotency()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("credit", "r1", "a1", TransactionType.CREDIT, 100, 1), default);
        await harness.Service.SubmitAsync(Request("debit", "r2", "a1", TransactionType.DEBIT, 40, 2), default);

        await harness.Processor.ProcessAvailableAsync(default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(60m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
        Assert.All(await harness.Db.Transactions.ToListAsync(), x => Assert.Equal(TransactionStatus.PROCESSED, x.Status));
    }

    [Fact]
    public async Task Identifies_duplicate_transaction_and_request_ids_and_rejects_conflicting_payloads()
    {
        using var harness = new TestHarness();
        var original = Request("txn-1", "request-1", "a1", TransactionType.CREDIT, 25, 1);
        await harness.Service.SubmitAsync(original, default);

        var duplicate = await harness.Service.SubmitAsync(Request("txn-1", "request-2", "a1", TransactionType.CREDIT, 25, 1), default);
        var repeatedRequest = await harness.Service.SubmitAsync(original, default);
        var conflict = await harness.Service.SubmitAsync(Request("txn-1", "request-3", "a1", TransactionType.CREDIT, 26, 1), default);

        Assert.True(duplicate.IsDuplicate);
        Assert.True(repeatedRequest.IsDuplicate);
        Assert.True(conflict.IsConflict);
        Assert.Single(await harness.Db.Transactions.ToListAsync());
        Assert.Equal(2, await harness.Db.DuplicateRequests.CountAsync());
    }

    [Fact]
    public async Task Waits_for_missing_sequence_then_processes_in_order_and_reports_gap()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("seq-2", "r2", "a1", TransactionType.DEBIT, 40, 2), default);
        await harness.Processor.ProcessAvailableAsync(default);
        var pending = await harness.Service.GetPendingAsync(default);
        Assert.Equal(1, pending.Single().MissingSequenceNumber);

        await harness.Service.SubmitAsync(Request("seq-1", "r1", "a1", TransactionType.CREDIT, 100, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(60m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
    }

    [Fact]
    public async Task Rejects_invalid_amount_without_stopping_other_transactions()
    {
        using var harness = new TestHarness();
        var input = harness.CreateInput();
        var invalid = await input.SubmitAsync(Request("bad", "bad-r", "bad-account", TransactionType.DEBIT, -10, 4), default);
        var valid = await input.SubmitAsync(Request("good", "good-r", "good-account", TransactionType.CREDIT, 20, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.True(invalid.IsInvalid);
        Assert.NotNull(invalid.Message);
        Assert.False(valid.IsInvalid);
        Assert.Equal("good", (await harness.Db.LedgerEntries.SingleAsync()).TransactionId);
    }

    [Fact]
    public async Task Duplicate_while_pending_is_tracked_without_financial_effects_then_original_processes_once()
    {
        using var harness = new TestHarness();
        var debit = Request("pending-debit", "pending-debit-request", "pending-account", TransactionType.DEBIT, 40, 2);

        await harness.Service.SubmitAsync(debit, default);
        await harness.Processor.ProcessAvailableAsync(default);
        var pending = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.RECEIVED, pending.Status);

        var replay = await harness.Service.SubmitAsync(debit, default);

        Assert.True(replay.IsDuplicate);
        Assert.Single(await harness.Db.Transactions.ToListAsync());
        Assert.Single(await harness.Db.DuplicateRequests.ToListAsync());
        var pendingAccount = await harness.Db.Accounts.SingleAsync();
        Assert.Equal(0m, pendingAccount.Balance);
        Assert.Equal(1, pendingAccount.NextSequenceNumber);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        await harness.Service.SubmitAsync(Request("pending-credit", "pending-credit-request", "pending-account", TransactionType.CREDIT, 100, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(60m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
        Assert.All(await harness.Db.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
    }

    [Fact]
    public async Task Duplicate_during_retry_is_tracked_and_retry_completes_without_duplicate_effect()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(1), maxRetries: 2, retryBaseDelayMilliseconds: 1);
        var request = Request("retry-replay", "retry-replay-request", "retry-replay-account", TransactionType.CREDIT, 25, 1);

        await harness.Service.SubmitAsync(request, default);
        await harness.Processor.ProcessAvailableAsync(default);
        var retryPending = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.RETRY_PENDING, retryPending.Status);
        Assert.Equal(1, retryPending.RetryCount);

        var replay = await harness.Service.SubmitAsync(request, default);

        Assert.True(replay.IsDuplicate);
        Assert.Equal(1, (await harness.Db.Transactions.SingleAsync()).RetryCount);
        Assert.Equal(TransactionStatus.RETRY_PENDING, (await harness.Db.Transactions.SingleAsync()).Status);
        Assert.Single(await harness.Db.DuplicateRequests.ToListAsync());
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        await Task.Delay(20);
        await harness.Processor.ProcessAvailableAsync(default);

        var transaction = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.PROCESSED, transaction.Status);
        Assert.Equal(1, transaction.RetryCount);
        Assert.Equal(25m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Retries_a_transient_failure_and_processes_successfully()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(1), maxRetries: 2);
        await harness.Service.SubmitAsync(Request("retry", "r", "a1", TransactionType.CREDIT, 10, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);
        Assert.Equal(TransactionStatus.RETRY_PENDING, (await harness.Db.Transactions.SingleAsync()).Status);
        await harness.Processor.ProcessAvailableAsync(default);

        var transaction = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.PROCESSED, transaction.Status);
        Assert.Equal(1, transaction.RetryCount);
        Assert.Equal(10m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Retries_after_two_simulated_failures_and_applies_financial_effect_once()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(2), maxRetries: 2, retryBaseDelayMilliseconds: 0);
        await harness.Service.SubmitAsync(Request("two-failures", "two-failures-request", "two-failures-account", TransactionType.CREDIT, 100, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);
        var firstFailure = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.RETRY_PENDING, firstFailure.Status);
        Assert.Equal(1, firstFailure.RetryCount);
        Assert.Equal("Simulated transient processing failure.", firstFailure.FailureReason);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        await harness.Processor.ProcessAvailableAsync(default);
        var secondFailure = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.RETRY_PENDING, secondFailure.Status);
        Assert.Equal(2, secondFailure.RetryCount);
        Assert.Equal("Simulated transient processing failure.", secondFailure.FailureReason);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        await harness.Processor.ProcessAvailableAsync(default);
        var recovered = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.PROCESSED, recovered.Status);
        Assert.Equal(2, recovered.RetryCount);
        Assert.Null(recovered.FailureReason);
        Assert.Equal(100m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Transient_failure_on_one_account_does_not_block_another_account()
    {
        using var harness = new TestHarness(new FailTransactionOnceSimulator("isolated-account-a"), maxRetries: 2, retryBaseDelayMilliseconds: 1000);
        await harness.Service.SubmitAsync(Request("isolated-account-a", "isolated-request-a", "isolated-a", TransactionType.CREDIT, 100, 1), default);
        await harness.Service.SubmitAsync(Request("isolated-account-b", "isolated-request-b", "isolated-b", TransactionType.CREDIT, 200, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(TransactionStatus.RETRY_PENDING, (await harness.Db.Transactions.SingleAsync(x => x.AccountId == "isolated-a")).Status);
        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.AccountId == "isolated-b")).Status);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "isolated-a")).Balance);
        Assert.Equal(200m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "isolated-b")).Balance);
        Assert.Single(await harness.Db.LedgerEntries.Where(x => x.AccountId == "isolated-b").ToListAsync());

        await Task.Delay(1100);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.AccountId == "isolated-a")).Status);
        Assert.Equal(100m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "isolated-a")).Balance);
        Assert.Equal(200m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "isolated-b")).Balance);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
        Assert.Equal(1, await harness.Db.LedgerEntries.CountAsync(x => x.AccountId == "isolated-a"));
        Assert.Equal(1, await harness.Db.LedgerEntries.CountAsync(x => x.AccountId == "isolated-b"));
    }

    [Fact]
    public async Task Execution_store_logs_retry_properties_success_and_exhaustion()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(1), maxRetries: 1, retryBaseDelayMilliseconds: 0);
        await harness.Service.SubmitAsync(Request("logged-retry", "logged-retry-request", "logged-retry-account", TransactionType.CREDIT, 15, 1), default);
        var transactionId = (await harness.Db.Transactions.SingleAsync()).Id;
        var logger = new RecordingLogger<TransactionExecutionStore>();
        var store = new TransactionExecutionStore(harness.Db, harness.FailureSimulator, new RetryService(harness.Configuration), logger);

        await store.ProcessOneAsync(transactionId, default);
        var scheduled = Assert.Single(logger.Entries, entry => entry.Message.Contains("Transaction retry scheduled.", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, scheduled.Level);
        Assert.Equal("logged-retry", scheduled.Properties["TransactionId"]);
        Assert.Equal(1, scheduled.Properties["RetryCount"]);
        Assert.Equal(0d, Convert.ToDouble(scheduled.Properties["DelayMilliseconds"]));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Transaction processing started.", StringComparison.Ordinal));

        await store.ProcessOneAsync(transactionId, default);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Transaction processed.", StringComparison.Ordinal));
        Assert.Equal(15m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());

        using var exhaustedHarness = new TestHarness(new FailNTimesSimulator(1), maxRetries: 0);
        await exhaustedHarness.Service.SubmitAsync(Request("logged-exhaustion", "logged-exhaustion-request", "logged-exhaustion-account", TransactionType.CREDIT, 15, 1), default);
        var exhaustedId = (await exhaustedHarness.Db.Transactions.SingleAsync()).Id;
        var exhaustionLogger = new RecordingLogger<TransactionExecutionStore>();
        var exhaustionStore = new TransactionExecutionStore(exhaustedHarness.Db, exhaustedHarness.FailureSimulator, new RetryService(exhaustedHarness.Configuration), exhaustionLogger);

        await exhaustionStore.ProcessOneAsync(exhaustedId, default);

        var exhausted = Assert.Single(exhaustionLogger.Entries, entry => entry.Message.Contains("Transaction failed after retry exhaustion.", StringComparison.Ordinal));
        Assert.Equal(1, exhausted.Properties["RetryCount"]);
        Assert.Equal(TransactionStatus.FAILED, (await exhaustedHarness.Db.Transactions.SingleAsync()).Status);
        Assert.Equal(0m, (await exhaustedHarness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await exhaustedHarness.Db.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Background_worker_logs_cycle_exception_and_continues_processing()
    {
        var processor = new ThrowOnceThenSucceedProcessor();
        var services = new ServiceCollection();
        services.AddScoped<ITransactionProcessor>(_ => processor);
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TransactionProcessing:PollingIntervalMilliseconds"] = "50"
        }).Build();
        var logger = new RecordingLogger<TransactionBackgroundService>();
        using var worker = new TransactionBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(), configuration, logger);

        await worker.StartAsync(CancellationToken.None);
        await processor.SecondCallCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StopAsync(timeout.Token);

        Assert.Equal(2, processor.CallCount);
        var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(error.Exception);
        Assert.Contains("processing cycle failed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Background_worker_passes_cancellation_and_stops_gracefully()
    {
        var processor = new CancellationObservingProcessor();
        var services = new ServiceCollection();
        services.AddScoped<ITransactionProcessor>(_ => processor);
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TransactionProcessing:PollingIntervalMilliseconds"] = "50"
        }).Build();
        using var worker = new TransactionBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(), configuration, new RecordingLogger<TransactionBackgroundService>());

        await worker.StartAsync(CancellationToken.None);
        await processor.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StopAsync(timeout.Token);

        Assert.True(processor.ObservedCancellation);
    }

    [Fact]
    public async Task Retry_pending_state_and_schedule_survive_database_service_recreation()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr08-retry-restart-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TransactionProcessing:MaxRetryAttempts"] = "2",
            ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
        }).Build();
        try
        {
            await using (var firstDb = new ApplicationDbContext(options))
            {
                await firstDb.Database.EnsureCreatedAsync();
                var repository = new TransactionRepository(firstDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                await service.SubmitAsync(Request("retry-restart", "retry-restart-request", "retry-restart-account", TransactionType.CREDIT, 40, 1), default);
                var processor = new TransactionProcessor(
                    repository,
                    new TransactionExecutionStore(firstDb, new FailNTimesSimulator(1), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance),
                    new RetryService(configuration), NullLogger<TransactionProcessor>.Instance);

                await processor.ProcessAvailableAsync(default);

                var pending = await firstDb.Transactions.SingleAsync();
                Assert.Equal(TransactionStatus.RETRY_PENDING, pending.Status);
                Assert.Equal(1, pending.RetryCount);
                Assert.NotNull(pending.NextAttemptAt);
                Assert.Equal(0m, (await firstDb.Accounts.SingleAsync()).Balance);
                Assert.Empty(await firstDb.LedgerEntries.ToListAsync());
            }

            await using (var recreatedDb = new ApplicationDbContext(options))
            {
                var pending = await recreatedDb.Transactions.SingleAsync();
                Assert.Equal(TransactionStatus.RETRY_PENDING, pending.Status);
                Assert.Equal(1, pending.RetryCount);
                Assert.NotNull(pending.NextAttemptAt);

                var repository = new TransactionRepository(recreatedDb);
                var processor = new TransactionProcessor(
                    repository,
                    new TransactionExecutionStore(recreatedDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance),
                    new RetryService(configuration), NullLogger<TransactionProcessor>.Instance);
                await processor.ProcessAvailableAsync(default);

                Assert.Equal(TransactionStatus.PROCESSED, (await recreatedDb.Transactions.SingleAsync()).Status);
                Assert.Equal(1, (await recreatedDb.Transactions.SingleAsync()).RetryCount);
                Assert.Equal(40m, (await recreatedDb.Accounts.SingleAsync()).Balance);
                Assert.Single(await recreatedDb.LedgerEntries.ToListAsync());
            }
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Processing_status_is_assigned_and_saved_at_the_controlled_execution_boundary()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("processing-observed", "processing-observed-request", "processing-account", TransactionType.CREDIT, 10, 1), default);
        var transaction = await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "processing-observed");

        var simulator = new ProcessingBoundarySimulator(harness.Db);
        var store = new TransactionExecutionStore(
            harness.Db,
            simulator,
            new RetryService(harness.Configuration),
            NullLogger<TransactionExecutionStore>.Instance);

        var progressed = await store.ProcessOneAsync(transaction.Id, default);

        Assert.True(progressed);
        Assert.True(simulator.ObservedProcessingStatus);
        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "processing-observed")).Status);
        Assert.Equal(10m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "processing-account")).Balance);
    }

    [Fact]
    public async Task Duplicate_while_processing_is_tracked_and_original_has_one_financial_effect()
    {
        using var harness = new TestHarness();
        var request = Request("processing-replay", "processing-replay-request", "processing-replay-account", TransactionType.CREDIT, 35, 1);
        await harness.Service.SubmitAsync(request, default);
        var transaction = await harness.Db.Transactions.SingleAsync();

        transaction.Status = TransactionStatus.PROCESSING;
        await harness.Db.SaveChangesAsync();

        var replay = await harness.Service.SubmitAsync(request, default);

        Assert.True(replay.IsDuplicate);
        Assert.Equal(TransactionStatus.PROCESSING, (await harness.Db.Transactions.SingleAsync()).Status);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.DuplicateRequests.ToListAsync());

        var store = new TransactionExecutionStore(harness.Db, new FailNTimesSimulator(0), new RetryService(harness.Configuration), NullLogger<TransactionExecutionStore>.Instance);
        Assert.True(await store.ProcessOneAsync(transaction.Id, default));

        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync()).Status);
        Assert.Equal(35m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Single(await harness.Db.DuplicateRequests.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_after_failed_status_is_tracked_without_restarting_or_applying_effects()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(10), maxRetries: 1);
        var request = Request("failed-replay", "failed-replay-request", "failed-replay-account", TransactionType.CREDIT, 50, 1);
        await harness.Service.SubmitAsync(request, default);
        await harness.Processor.ProcessAvailableAsync(default);
        await harness.Processor.ProcessAvailableAsync(default);

        var failed = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.FAILED, failed.Status);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        var replay = await harness.Service.SubmitAsync(request, default);

        Assert.True(replay.IsDuplicate);
        Assert.Equal(TransactionStatus.FAILED, (await harness.Db.Transactions.SingleAsync()).Status);
        Assert.Equal(2, (await harness.Db.Transactions.SingleAsync()).RetryCount);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Single(await harness.Db.DuplicateRequests.ToListAsync());
    }

    [Fact]
    public async Task Marks_transaction_failed_after_retry_exhaustion_and_advances_sequence()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(10), maxRetries: 1);
        await harness.Service.SubmitAsync(Request("exhaust", "r", "a1", TransactionType.CREDIT, 10, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);
        await harness.Processor.ProcessAvailableAsync(default);

        var transaction = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.FAILED, transaction.Status);
        Assert.Equal(2, transaction.RetryCount);
        Assert.Equal(2, (await harness.Db.Accounts.SingleAsync()).NextSequenceNumber);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal("Simulated transient processing failure.", transaction.FailureReason);
    }

    [Fact]
    public async Task Recovers_received_work_after_database_context_restart()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("recover", "r", "a1", TransactionType.CREDIT, 17, 1), default);
        await harness.Db.DisposeAsync();
        harness.ReplaceDbContext();

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync()).Status);
        Assert.Equal(17m, (await harness.Db.Accounts.SingleAsync()).Balance);
    }

    [Fact]
    public async Task Duplicate_after_database_context_recreation_is_persisted_and_has_no_new_effect()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr05-restart-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        try
        {
            await using (var firstDb = new ApplicationDbContext(options))
            {
                await firstDb.Database.EnsureCreatedAsync();
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var repository = new TransactionRepository(firstDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                var request = Request("restart-idempotent", "restart-idempotent-request", "restart-idempotent-account", TransactionType.CREDIT, 30, 1);
                await service.SubmitAsync(request, default);
                var processor = new TransactionProcessor(
                    repository,
                    new TransactionExecutionStore(firstDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance),
                    new RetryService(configuration),
                    NullLogger<TransactionProcessor>.Instance);
                await processor.ProcessAvailableAsync(default);

                Assert.Equal(TransactionStatus.PROCESSED, (await firstDb.Transactions.SingleAsync()).Status);
                Assert.Equal(30m, (await firstDb.Accounts.SingleAsync()).Balance);
                Assert.Single(await firstDb.LedgerEntries.ToListAsync());
            }

            await using (var restartedDb = new ApplicationDbContext(options))
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var repository = new TransactionRepository(restartedDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                var replay = await service.SubmitAsync(Request("restart-idempotent", "restart-idempotent-request", "restart-idempotent-account", TransactionType.CREDIT, 30, 1), default);

                Assert.True(replay.IsDuplicate);
                Assert.Equal(TransactionStatus.PROCESSED, (await restartedDb.Transactions.SingleAsync()).Status);
                Assert.Equal(30m, (await restartedDb.Accounts.SingleAsync()).Balance);
                Assert.Single(await restartedDb.LedgerEntries.ToListAsync());
                Assert.Single(await restartedDb.DuplicateRequests.ToListAsync());
            }
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Controlled_save_failure_rolls_back_balance_ledger_and_status_then_retry_applies_once()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr05-rollback-{Guid.NewGuid():N}.db");
        var baseOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        try
        {
            Guid transactionId;
            await using (var submissionDb = new ApplicationDbContext(baseOptions))
            {
                await submissionDb.Database.EnsureCreatedAsync();
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var repository = new TransactionRepository(submissionDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                await service.SubmitAsync(Request("rollback-once", "rollback-once-request", "rollback-account", TransactionType.CREDIT, 25, 1), default);
                transactionId = (await submissionDb.Transactions.SingleAsync()).Id;
            }

            var failure = new FailOnSecondSaveInterceptor();
            var failingOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={databasePath};Pooling=False")
                .AddInterceptors(failure)
                .Options;

            await using (var failingDb = new ApplicationDbContext(failingOptions))
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var store = new TransactionExecutionStore(failingDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance);

                await Assert.ThrowsAsync<InvalidOperationException>(() => store.ProcessOneAsync(transactionId, default));
            }

            await using (var verificationDb = new ApplicationDbContext(baseOptions))
            {
                var transaction = await verificationDb.Transactions.SingleAsync();
                Assert.Equal(TransactionStatus.RECEIVED, transaction.Status);
                Assert.Equal(0, transaction.RetryCount);
                Assert.Null(transaction.ProcessedAt);
                Assert.Equal(0m, (await verificationDb.Accounts.SingleAsync()).Balance);
                Assert.Empty(await verificationDb.LedgerEntries.ToListAsync());

                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var store = new TransactionExecutionStore(verificationDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance);
                await store.ProcessOneAsync(transactionId, default);

                Assert.Equal(TransactionStatus.PROCESSED, (await verificationDb.Transactions.SingleAsync()).Status);
                Assert.Equal(25m, (await verificationDb.Accounts.SingleAsync()).Balance);
                Assert.Single(await verificationDb.LedgerEntries.ToListAsync());
            }
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Concurrent_conflicting_submissions_accept_one_and_reject_one_with_http_conflict()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr06-concurrent-conflict-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        try
        {
            await using var firstDb = new ApplicationDbContext(options);
            await using var secondDb = new ApplicationDbContext(options);
            await firstDb.Database.EnsureCreatedAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TransactionProcessing:MaxRetryAttempts"] = "1",
                ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
            }).Build();

            var firstService = new TransactionService(new TransactionRepository(firstDb), new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
            var secondService = new TransactionService(new TransactionRepository(secondDb), new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
            var firstInput = new ValidatingTransactionInput(new TransactionServiceInput(firstService), new TransactionValidationService(), NullLogger<ValidatingTransactionInput>.Instance);
            var secondInput = new ValidatingTransactionInput(new TransactionServiceInput(secondService), new TransactionValidationService(), NullLogger<ValidatingTransactionInput>.Instance);
            var firstController = new TransactionsController(firstInput, firstService);
            var secondController = new TransactionsController(secondInput, secondService);

            var firstRequest = Request("concurrent-conflict-id", "concurrent-conflict-request-1", "concurrent-conflict-account", TransactionType.CREDIT, 100, 1);
            var conflictingRequest = Request("concurrent-conflict-id", "concurrent-conflict-request-2", "concurrent-conflict-account", TransactionType.CREDIT, 101, 1);

            var responses = await Task.WhenAll(
                firstController.Submit(firstRequest, default),
                secondController.Submit(conflictingRequest, default));

            Assert.Contains(responses, response => response is AcceptedAtActionResult);
            Assert.Contains(responses, response => response is ConflictObjectResult);

            await using var verificationDb = new ApplicationDbContext(options);
            var transaction = await verificationDb.Transactions.SingleAsync();

            var store = new TransactionExecutionStore(verificationDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance);
            await store.ProcessOneAsync(transaction.Id, default);

            transaction = await verificationDb.Transactions.SingleAsync();
            var account = await verificationDb.Accounts.SingleAsync();
            var ledger = await verificationDb.LedgerEntries.SingleAsync();
            Assert.Equal(TransactionStatus.PROCESSED, transaction.Status);
            Assert.Equal(transaction.Amount, account.Balance);
            Assert.Equal(transaction.Amount, ledger.Amount);
            Assert.Single(await verificationDb.LedgerEntries.ToListAsync());
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Concurrent_duplicate_submissions_create_one_transaction_and_no_duplicate_effects()
    {
        using var harness = new TestHarness();
        var request = Request("concurrent", "original-request", "a1", TransactionType.CREDIT, 17, 1);
        await harness.Service.SubmitAsync(request, default);

        var submissions = Enumerable.Range(0, 8).Select(async i =>
        {
            await using var db = harness.CreateDbContext();
            var service = harness.CreateService(db);
            return await service.SubmitAsync(Request("concurrent", $"duplicate-{i}", "a1", TransactionType.CREDIT, 17, 1), default);
        });
        var results = await Task.WhenAll(submissions);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.All(results, result => Assert.True(result.IsDuplicate));
        Assert.Single(await harness.Db.Transactions.ToListAsync());
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal(17m, (await harness.Db.Accounts.SingleAsync()).Balance);
    }

    [Fact]
    public async Task Two_processing_operations_only_apply_one_successful_financial_effect()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr04-concurrent-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
            await using var submissionDb = new ApplicationDbContext(options);
            await submissionDb.Database.EnsureCreatedAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TransactionProcessing:MaxRetryAttempts"] = "1",
                ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
            }).Build();
            var repository = new TransactionRepository(submissionDb);
            var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
            await service.SubmitAsync(Request("concurrent-process", "concurrent-process-request", "concurrent-process-account", TransactionType.CREDIT, 25, 1), default);
            var transactionId = (await submissionDb.Transactions.SingleAsync()).Id;

            async Task<bool> AttemptAsync()
            {
                await using var db = new ApplicationDbContext(options);
                var store = new TransactionExecutionStore(db, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance);
                try
                {
                    return await store.ProcessOneAsync(transactionId, default);
                }
                catch (DbUpdateException)
                {
                    return false;
                }
                catch (SqliteException)
                {
                    return false;
                }
            }

            var results = await Task.WhenAll(AttemptAsync(), AttemptAsync());

            await using var verificationDb = new ApplicationDbContext(options);
            Assert.Equal(1, results.Count(x => x));
            Assert.Equal(TransactionStatus.PROCESSED, (await verificationDb.Transactions.SingleAsync()).Status);
            Assert.Equal(25m, (await verificationDb.Accounts.SingleAsync()).Balance);
            Assert.Single(await verificationDb.LedgerEntries.ToListAsync());
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Terminal_and_future_retry_states_cannot_be_processed_before_allowed()
    {
        using var harness = new TestHarness(new FailNTimesSimulator(10), maxRetries: 1);
        await harness.Service.SubmitAsync(Request("terminal-failed", "terminal-failed-request", "terminal-failed-account", TransactionType.CREDIT, 10, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);
        await harness.Processor.ProcessAvailableAsync(default);
        var failed = await harness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.FAILED, failed.Status);

        var store = new TransactionExecutionStore(harness.Db, harness.FailureSimulator, new RetryService(harness.Configuration), NullLogger<TransactionExecutionStore>.Instance);
        Assert.False(await store.ProcessOneAsync(failed.Id, default));

        using var retryHarness = new TestHarness(new FailNTimesSimulator(1), maxRetries: 2, retryBaseDelayMilliseconds: 10000);
        await retryHarness.Service.SubmitAsync(Request("retry-not-due", "retry-not-due-request", "retry-not-due-account", TransactionType.CREDIT, 10, 1), default);
        await retryHarness.Processor.ProcessAvailableAsync(default);
        var retryPending = await retryHarness.Db.Transactions.SingleAsync();
        Assert.Equal(TransactionStatus.RETRY_PENDING, retryPending.Status);

        var retryStore = new TransactionExecutionStore(retryHarness.Db, retryHarness.FailureSimulator, new RetryService(retryHarness.Configuration), NullLogger<TransactionExecutionStore>.Instance);
        Assert.False(await retryStore.ProcessOneAsync(retryPending.Id, default));
        Assert.Equal(TransactionStatus.RETRY_PENDING, (await retryHarness.Db.Transactions.SingleAsync()).Status);

        await retryHarness.Service.SubmitAsync(Request("processed-terminal", "processed-terminal-request", "processed-terminal-account", TransactionType.CREDIT, 10, 1), default);
        await retryHarness.Processor.ProcessAvailableAsync(default);
        var processed = await retryHarness.Db.Transactions.SingleAsync(x => x.TransactionId == "processed-terminal");
        Assert.Equal(TransactionStatus.PROCESSED, processed.Status);
        Assert.False(await retryStore.ProcessOneAsync(processed.Id, default));
        Assert.Equal(TransactionStatus.PROCESSED, (await retryHarness.Db.Transactions.SingleAsync(x => x.TransactionId == "processed-terminal")).Status);
    }

    [Fact]
    public async Task Arrival_order_321_processes_in_sequence_and_produces_expected_balance()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("arrival-3", "arrival-r3", "arrival-account", TransactionType.CREDIT, 25, 3), default);
        await harness.Service.SubmitAsync(Request("arrival-2", "arrival-r2", "arrival-account", TransactionType.DEBIT, 40, 2), default);
        await harness.Service.SubmitAsync(Request("arrival-1", "arrival-r1", "arrival-account", TransactionType.CREDIT, 100, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(85m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(3, await harness.Db.LedgerEntries.CountAsync());
        Assert.All(await harness.Db.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
        Assert.Equal(4, (await harness.Db.Accounts.SingleAsync()).NextSequenceNumber);
    }

    [Fact]
    public async Task Ordering_is_independent_per_account()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("account-a-2", "account-a-r2", "FR07-ACC-A", TransactionType.CREDIT, 50, 2), default);
        await harness.Service.SubmitAsync(Request("account-b-1", "account-b-r1", "FR07-ACC-B", TransactionType.CREDIT, 200, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-ACC-A")).Balance);
        Assert.Equal(200m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-ACC-B")).Balance);
        Assert.Equal(TransactionStatus.RECEIVED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "account-a-2")).Status);

        await harness.Service.SubmitAsync(Request("account-a-1", "account-a-r1", "FR07-ACC-A", TransactionType.CREDIT, 100, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(150m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-ACC-A")).Balance);
        Assert.All(await harness.Db.Transactions.Where(x => x.AccountId == "FR07-ACC-A").ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
        Assert.Equal(3, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-ACC-A")).NextSequenceNumber);
    }

    [Fact]
    public async Task Multiple_future_transactions_remain_pending_then_process_in_sequence()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("pending-5", "pending-r5", "multiple-pending", TransactionType.CREDIT, 10, 5), default);
        await harness.Service.SubmitAsync(Request("pending-4", "pending-r4", "multiple-pending", TransactionType.CREDIT, 20, 4), default);
        await harness.Service.SubmitAsync(Request("pending-3", "pending-r3", "multiple-pending", TransactionType.CREDIT, 30, 3), default);

        await harness.Processor.ProcessAvailableAsync(default);
        var pending = await harness.Service.GetPendingAsync(default);

        Assert.Equal(3, pending.Count);
        Assert.All(pending, item => Assert.Equal(1, item.ExpectedSequenceNumber));
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);

        await harness.Service.SubmitAsync(Request("pending-1", "pending-r1", "multiple-pending", TransactionType.CREDIT, 50, 1), default);
        await harness.Service.SubmitAsync(Request("pending-2", "pending-r2", "multiple-pending", TransactionType.CREDIT, 40, 2), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(150m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(5, await harness.Db.LedgerEntries.CountAsync());
        Assert.All(await harness.Db.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
        Assert.Equal(6, (await harness.Db.Accounts.SingleAsync()).NextSequenceNumber);
    }

    [Fact]
    public async Task Retry_success_blocks_then_unlocks_the_next_sequence()
    {
        using var harness = new TestHarness(new FailTransactionOnceSimulator("retry-order-1"), maxRetries: 2);
        await harness.Service.SubmitAsync(Request("retry-order-1", "retry-order-r1", "retry-order-account", TransactionType.CREDIT, 100, 1), default);
        await harness.Service.SubmitAsync(Request("retry-order-2", "retry-order-r2", "retry-order-account", TransactionType.DEBIT, 40, 2), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(TransactionStatus.RETRY_PENDING, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "retry-order-1")).Status);
        Assert.Equal(TransactionStatus.RECEIVED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "retry-order-2")).Status);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(60m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
        Assert.All(await harness.Db.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
    }

    [Fact]
    public async Task Retry_exhaustion_consumes_failed_sequence_and_rest_of_policy_is_observable()
    {
        using var harness = new TestHarness(new FailTransactionNTimesSimulator("exhaust-order-1", 10), maxRetries: 1);
        await harness.Service.SubmitAsync(Request("exhaust-order-1", "exhaust-order-r1", "exhaust-order-account", TransactionType.CREDIT, 100, 1), default);
        await harness.Service.SubmitAsync(Request("exhaust-order-2", "exhaust-order-r2", "exhaust-order-account", TransactionType.CREDIT, 50, 2), default);

        await harness.Processor.ProcessAvailableAsync(default);
        await harness.Processor.ProcessAvailableAsync(default);

        var failed = await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "exhaust-order-1");
        Assert.Equal(TransactionStatus.FAILED, failed.Status);
        Assert.Equal(2, failed.RetryCount);
        Assert.Equal("Simulated transient processing failure.", failed.FailureReason);

        var account = await harness.Db.Accounts.SingleAsync();
        Assert.Equal(50m, account.Balance);
        Assert.Equal(3, account.NextSequenceNumber);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "exhaust-order-2")).Status);
    }

    [Fact]
    public async Task Restarted_pending_sequence_recovers_and_processes_after_missing_sequence_arrives()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr07-restart-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        try
        {
            await using (var firstDb = new ApplicationDbContext(options))
            {
                await firstDb.Database.EnsureCreatedAsync();
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var repository = new TransactionRepository(firstDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                await service.SubmitAsync(Request("restart-fr07-3", "restart-fr07-r3", "restart-fr07-account", TransactionType.CREDIT, 25, 3), default);
                await service.SubmitAsync(Request("restart-fr07-2", "restart-fr07-r2", "restart-fr07-account", TransactionType.DEBIT, 40, 2), default);

                Assert.All(await firstDb.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.RECEIVED, transaction.Status));
            }

            await using (var restartedDb = new ApplicationDbContext(options))
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TransactionProcessing:MaxRetryAttempts"] = "1",
                    ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
                }).Build();
                var repository = new TransactionRepository(restartedDb);
                var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);
                Assert.Equal(2, await restartedDb.Transactions.CountAsync());
                Assert.All(await restartedDb.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.RECEIVED, transaction.Status));

                await service.SubmitAsync(Request("restart-fr07-1", "restart-fr07-r1", "restart-fr07-account", TransactionType.CREDIT, 100, 1), default);
                var processor = new TransactionProcessor(repository, new TransactionExecutionStore(restartedDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance), new RetryService(configuration), NullLogger<TransactionProcessor>.Instance);
                await processor.ProcessAvailableAsync(default);

                Assert.Equal(85m, (await restartedDb.Accounts.SingleAsync()).Balance);
                Assert.Equal(3, await restartedDb.LedgerEntries.CountAsync());
                Assert.All(await restartedDb.Transactions.ToListAsync(), transaction => Assert.Equal(TransactionStatus.PROCESSED, transaction.Status));
            }
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Invalid_sequence_one_does_not_unblock_sequence_two_or_block_other_accounts()
    {
        using var harness = new TestHarness();
        var invalid = await harness.CreateInput().SubmitAsync(Request("invalid-gap-1", "invalid-gap-r1", "FR07-GAP", TransactionType.DEBIT, -10, 1), default);
        await harness.Service.SubmitAsync(Request("valid-gap-2", "valid-gap-r2", "FR07-GAP", TransactionType.CREDIT, 100, 2), default);
        await harness.Service.SubmitAsync(Request("other-account-1", "other-account-r1", "FR07-OTHER", TransactionType.CREDIT, 200, 1), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.True(invalid.IsInvalid);
        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-GAP")).Balance);
        Assert.Equal(TransactionStatus.RECEIVED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "valid-gap-2")).Status);
        Assert.Equal(200m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "FR07-OTHER")).Balance);
        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "other-account-1")).Status);
        Assert.Equal(1, await harness.Db.LedgerEntries.CountAsync());
    }

    [Fact]
    public async Task Concurrent_mixed_sequence_processing_preserves_account_order_and_no_duplicate_effects()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"l2-fr07-concurrent-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        try
        {
            await using var submissionDb = new ApplicationDbContext(options);
            await submissionDb.Database.EnsureCreatedAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TransactionProcessing:MaxRetryAttempts"] = "1",
                ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
            }).Build();
            var repository = new TransactionRepository(submissionDb);
            var service = new TransactionService(repository, new IdempotencyService(), configuration, NullLogger<TransactionService>.Instance);

            await service.SubmitAsync(Request("mixed-a1", "mixed-ar1", "FR07-CON-A", TransactionType.CREDIT, 100, 1), default);
            await service.SubmitAsync(Request("mixed-a2", "mixed-ar2", "FR07-CON-A", TransactionType.DEBIT, 40, 2), default);
            await service.SubmitAsync(Request("mixed-b1", "mixed-br1", "FR07-CON-B", TransactionType.CREDIT, 200, 1), default);

            var a1 = await submissionDb.Transactions.SingleAsync(x => x.TransactionId == "mixed-a1");
            var a2 = await submissionDb.Transactions.SingleAsync(x => x.TransactionId == "mixed-a2");
            var b1 = await submissionDb.Transactions.SingleAsync(x => x.TransactionId == "mixed-b1");

            async Task<bool> AttemptAsync(Guid transactionId)
            {
                await using var db = new ApplicationDbContext(options);
                var store = new TransactionExecutionStore(db, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance);
                return await store.ProcessOneAsync(transactionId, default);
            }

            await Task.WhenAll(AttemptAsync(a1.Id), AttemptAsync(a1.Id), AttemptAsync(a2.Id), AttemptAsync(b1.Id));

            await using var verificationDb = new ApplicationDbContext(options);
            var processor = new TransactionProcessor(
                new TransactionRepository(verificationDb),
                new TransactionExecutionStore(verificationDb, new FailNTimesSimulator(0), new RetryService(configuration), NullLogger<TransactionExecutionStore>.Instance),
                new RetryService(configuration),
                NullLogger<TransactionProcessor>.Instance);
            await processor.ProcessAvailableAsync(default);

            Assert.Equal(60m, (await verificationDb.Accounts.SingleAsync(x => x.AccountId == "FR07-CON-A")).Balance);
            Assert.Equal(200m, (await verificationDb.Accounts.SingleAsync(x => x.AccountId == "FR07-CON-B")).Balance);
            Assert.Equal(3, await verificationDb.LedgerEntries.CountAsync());
            Assert.Equal(3, await verificationDb.Transactions.CountAsync(x => x.Status == TransactionStatus.PROCESSED));
        }
        finally
        {
            foreach (var suffix in new[] { string.Empty, "-shm", "-wal" })
            {
                var path = databasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Configured_initial_sequence_allows_sequence_five_account_transaction()
    {
        using var harness = new TestHarness(initialSequences: new Dictionary<string, string?> { ["TransactionProcessing:InitialSequences:acc5"] = "5" });
        await harness.Service.SubmitAsync(Request("seq-5", "r5", "acc5", TransactionType.CREDIT, 5, 5), default);
        await harness.Processor.ProcessAvailableAsync(default);

        var account = await harness.Db.Accounts.SingleAsync();
        Assert.Equal(6, account.NextSequenceNumber);
        Assert.Equal(5m, account.Balance);
    }

    [Fact]
    public async Task Sample_batch_produces_expected_balances_duplicates_and_retry_count()
    {
        using var harness = new TestHarness(
            new FailTransactionOnceSimulator("TXN-2005"),
            maxRetries: 1,
            initialSequences: new Dictionary<string, string?> { ["TransactionProcessing:InitialSequences:ACC-203"] = "5" });

        await harness.Service.SubmitAsync(Request("TXN-2002", "REQ-2", "ACC-201", TransactionType.DEBIT, 40, 2), default);
        await harness.Service.SubmitAsync(Request("TXN-2001", "REQ-1", "ACC-201", TransactionType.CREDIT, 100, 1), default);
        var duplicate = await harness.Service.SubmitAsync(Request("TXN-2002", "REQ-2-DUP", "ACC-201", TransactionType.DEBIT, 40, 2), default);
        await harness.Service.SubmitAsync(Request("TXN-2003", "REQ-3", "ACC-201", TransactionType.CREDIT, 25, 3), default);
        var invalid = await harness.CreateInput().SubmitAsync(Request("TXN-2004", "REQ-4", "ACC-202", TransactionType.DEBIT, -10, 4), default);
        await harness.Service.SubmitAsync(Request("TXN-2005", "REQ-5", "ACC-203", TransactionType.CREDIT, 500, 5), default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.True(duplicate.IsDuplicate);
        Assert.True(invalid.IsInvalid);
        Assert.Equal(85m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "ACC-201")).Balance);
        Assert.Equal(500m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "ACC-203")).Balance);
        Assert.Equal(1, await harness.Db.LedgerEntries.CountAsync(x => x.TransactionId == "TXN-2002"));
        var summary = await new TransactionRepository(harness.Db).GetSummaryAsync(default);
        Assert.Equal(4, summary.TotalReceived);
        Assert.Equal(4, summary.TotalProcessed);
        Assert.Equal(1, summary.TotalDuplicates);
        Assert.Equal(0, summary.TotalFailed);
        Assert.Equal(1, summary.TotalRetries);
        Assert.Equal(0, summary.TotalPending);
    }

    [Fact]
    public async Task Reversal_references_processed_transaction_and_cannot_be_applied_twice()
    {
        using var harness = new TestHarness();
        await harness.Service.SubmitAsync(Request("original", "r1", "a1", TransactionType.CREDIT, 50, 1), default);
        var reversal = new TransactionRequestDto
        {
            TransactionId = "reversal", RequestId = "r2", AccountId = "a1",
            TransactionType = TransactionType.REVERSAL, Amount = 50, Currency = "INR",
            SequenceNumber = 2, OriginalTransactionId = "original"
        };
        var repeatedReversal = new TransactionRequestDto
        {
            TransactionId = "reversal-2", RequestId = "r3", AccountId = "a1",
            TransactionType = TransactionType.REVERSAL, Amount = 50, Currency = "INR",
            SequenceNumber = 3, OriginalTransactionId = "original"
        };
        await harness.Service.SubmitAsync(reversal, default);
        await harness.Service.SubmitAsync(repeatedReversal, default);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal(0m, (await harness.Db.Accounts.SingleAsync()).Balance);
        Assert.Equal(TransactionStatus.PROCESSED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "reversal")).Status);
        Assert.Equal(TransactionStatus.FAILED, (await harness.Db.Transactions.SingleAsync(x => x.TransactionId == "reversal-2")).Status);
        Assert.Equal(-50m, (await harness.Db.LedgerEntries.SingleAsync(x => x.TransactionId == "reversal")).Amount);
        Assert.Equal(2, await harness.Db.LedgerEntries.CountAsync());
    }

    [Fact]
    public async Task Api_submission_uses_current_input_adapter_and_preserves_duplicate_and_balance_behavior()
    {
        using var harness = new TestHarness();
        var controller = new TransactionsController(harness.CreateInput(), harness.Service);
        var request = Request("api-txn", "api-request", "api-account", TransactionType.CREDIT, 85, 1);

        var accepted = await controller.Submit(request, default);
        await harness.Processor.ProcessAvailableAsync(default);
        var duplicate = await controller.Submit(request, default);

        Assert.IsType<AcceptedAtActionResult>(accepted);
        Assert.IsType<OkObjectResult>(duplicate);
        Assert.Equal(85m, (await harness.Db.Accounts.SingleAsync(x => x.AccountId == "api-account")).Balance);
        Assert.Single(await harness.Db.LedgerEntries.ToListAsync());
        Assert.Equal(1, (await new TransactionRepository(harness.Db).GetSummaryAsync(default)).TotalDuplicates);
    }

    [Fact]
    public async Task Alternative_input_adapter_can_be_replaced_without_changing_controller()
    {
        using var harness = new TestHarness();
        var request = Request("alternate-txn", "alternate-request", "alternate-account", TransactionType.CREDIT, 12, 1);
        var acceptedTransaction = new Transaction
        {
            TransactionId = request.TransactionId,
            RequestId = request.RequestId,
            AccountId = request.AccountId,
            TransactionType = TransactionType.CREDIT,
            Amount = request.Amount,
            Currency = request.Currency,
            SequenceNumber = request.SequenceNumber
        };
        var alternativeAdapter = new SubstituteTransactionInput(new SubmissionResult(acceptedTransaction, false, false, null));
        var registrations = new ServiceCollection();
        registrations.AddApplication();
        registrations.AddLogging();
        registrations.Replace(ServiceDescriptor.Scoped<ITransactionService>(_ => harness.Service));
        registrations.Replace(ServiceDescriptor.Singleton<ITransactionInputAdapter>(alternativeAdapter));
        using var provider = registrations.BuildServiceProvider();
        var selectedAdapter = provider.GetRequiredService<ITransactionInputAdapter>();
        var selectedInput = provider.GetRequiredService<ITransactionInput>();
        var controller = new TransactionsController(selectedInput, harness.Service);
        using var cancellationSource = new CancellationTokenSource();

        var result = await controller.Submit(request, cancellationSource.Token);

        Assert.Same(alternativeAdapter, selectedAdapter);
        Assert.Same(request, alternativeAdapter.ReceivedRequest);
        Assert.Equal(cancellationSource.Token, alternativeAdapter.ReceivedCancellationToken);
        Assert.IsType<AcceptedAtActionResult>(result);
        Assert.Empty(await harness.Db.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Invalid_request_is_rejected_before_alternative_input_adapter_is_called()
    {
        using var harness = new TestHarness();
        var request = Request("invalid-alternate", "invalid-alternate-request", "invalid-alternate-account", TransactionType.CREDIT, 0, 1);
        var alternativeAdapter = new SubstituteTransactionInput(new SubmissionResult(null, false, false, null));
        var registrations = new ServiceCollection();
        registrations.AddApplication();
        registrations.AddLogging();
        registrations.Replace(ServiceDescriptor.Scoped<ITransactionService>(_ => harness.Service));
        registrations.Replace(ServiceDescriptor.Singleton<ITransactionInputAdapter>(alternativeAdapter));
        using var provider = registrations.BuildServiceProvider();
        var controller = new TransactionsController(provider.GetRequiredService<ITransactionInput>(), harness.Service);

        var result = await controller.Submit(request, default);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("Amount must be greater than zero.", badRequest.Value!.ToString());
        Assert.Null(alternativeAdapter.ReceivedRequest);
        Assert.Empty(await harness.Db.Transactions.ToListAsync());
        Assert.Empty(await harness.Db.Accounts.ToListAsync());
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
    }

    private static TransactionRequestDto Request(string transactionId, string requestId, string accountId, TransactionType type, decimal amount, int sequence) => new()
    {
        TransactionId = transactionId,
        RequestId = requestId,
        AccountId = accountId,
        TransactionType = type,
        Amount = amount,
        Currency = "INR",
        SequenceNumber = sequence
    };

    private sealed class TestHarness : IDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly IConfiguration _configuration;
        private readonly ITransientFailureSimulator _failureSimulator;
        private DbContextOptions<ApplicationDbContext> _options = null!;

        public TestHarness(ITransientFailureSimulator? failureSimulator = null, int maxRetries = 1, Dictionary<string, string?>? initialSequences = null, int retryBaseDelayMilliseconds = 0)
        {
            _connection.Open();
            _failureSimulator = failureSimulator ?? new FailNTimesSimulator(0);
            var settings = new Dictionary<string, string?>
            {
                ["TransactionProcessing:MaxRetryAttempts"] = maxRetries.ToString(),
                ["TransactionProcessing:RetryBaseDelayMilliseconds"] = retryBaseDelayMilliseconds.ToString()
            };
            if (initialSequences is not null)
                foreach (var pair in initialSequences) settings[pair.Key] = pair.Value;
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
            Db = CreateDbContext();
            Db.Database.EnsureCreated();
        }

        public ApplicationDbContext Db { get; private set; }
        public IConfiguration Configuration => _configuration;
        public ITransientFailureSimulator FailureSimulator => _failureSimulator;
        public ITransactionService Service => CreateService(Db);
        public ITransactionInput CreateInput(ITransactionInputAdapter? adapter = null) => new ValidatingTransactionInput(
            adapter ?? new TransactionServiceInput(Service), new TransactionValidationService(),
            NullLogger<ValidatingTransactionInput>.Instance);
        public TransactionProcessor Processor => new(
            new TransactionRepository(Db),
            new TransactionExecutionStore(Db, _failureSimulator, new RetryService(_configuration), NullLogger<TransactionExecutionStore>.Instance),
            new RetryService(_configuration),
            NullLogger<TransactionProcessor>.Instance);

        public ApplicationDbContext CreateDbContext() => new(_options);

        public ITransactionService CreateService(ApplicationDbContext db) => new TransactionService(
            new TransactionRepository(db), new IdempotencyService(), _configuration,
            NullLogger<TransactionService>.Instance);

        public void ReplaceDbContext()
        {
            Db = CreateDbContext();
        }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private sealed class SubstituteTransactionInput(SubmissionResult result) : ITransactionInputAdapter
    {
        public TransactionRequestDto? ReceivedRequest { get; private set; }
        public CancellationToken ReceivedCancellationToken { get; private set; }

        public Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken)
        {
            ReceivedRequest = request;
            ReceivedCancellationToken = cancellationToken;
            return Task.FromResult(result);
        }
    }

    private sealed record CapturedLog(LogLevel Level, string Message, Exception? Exception, IReadOnlyDictionary<string, object?> Properties);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<CapturedLog> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new CapturedLog(logLevel, formatter(state, exception), exception, properties));
        }
    }

    private sealed class ThrowOnceThenSucceedProcessor : ITransactionProcessor
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource SecondCallCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ProcessAvailableAsync(CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 1) throw new InvalidOperationException("Controlled worker-cycle failure.");
            SecondCallCompleted.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class CancellationObservingProcessor : ITransactionProcessor
    {
        public TaskCompletionSource ProcessingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ObservedCancellation { get; private set; }

        public async Task ProcessAvailableAsync(CancellationToken cancellationToken)
        {
            ProcessingStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ObservedCancellation = true;
                throw;
            }
        }
    }

    private sealed class FailOnSecondSaveInterceptor : SaveChangesInterceptor
    {
        private int _saveCount;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _saveCount++;
            if (_saveCount == 2)
                throw new InvalidOperationException("Controlled test database persistence failure.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ProcessingBoundarySimulator(ApplicationDbContext db) : ITransientFailureSimulator
    {
        public bool ObservedProcessingStatus { get; private set; }

        public bool ShouldFail(Transaction transaction)
        {
            var persisted = db.Transactions.AsNoTracking().Single(x => x.Id == transaction.Id);
            ObservedProcessingStatus = transaction.Status == TransactionStatus.PROCESSING &&
                persisted.Status == TransactionStatus.PROCESSING;
            return false;
        }
    }

    private sealed class FailTransactionNTimesSimulator(string transactionId, int failures) : ITransientFailureSimulator
    {
        private int _remaining = failures;
        public bool ShouldFail(Transaction transaction)
        {
            if (transaction.TransactionId != transactionId) return false;
            return Interlocked.Decrement(ref _remaining) >= 0;
        }
    }

    private sealed class FailNTimesSimulator(int failures) : ITransientFailureSimulator
    {
        private int _remaining = failures;
        public bool ShouldFail(Transaction transaction) => Interlocked.Decrement(ref _remaining) >= 0;
    }

    private sealed class FailTransactionOnceSimulator(string transactionId) : ITransientFailureSimulator
    {
        private int _hasFailed;
        public bool ShouldFail(Transaction transaction) =>
            transaction.TransactionId == transactionId && Interlocked.Exchange(ref _hasFailed, 1) == 0;
    }
}
