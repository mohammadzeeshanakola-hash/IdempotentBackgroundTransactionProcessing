using IdempotentBackgroundTransactionProcessing.Controllers;
using IdempotentBackgroundTransactionProcessing.Application;
using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using IdempotentBackgroundTransactionProcessing.Repositories;
using IdempotentBackgroundTransactionProcessing.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        var invalid = await harness.Service.SubmitAsync(Request("bad", "bad-r", "bad-account", TransactionType.DEBIT, -10, 4), default);
        var valid = await harness.Service.SubmitAsync(Request("good", "good-r", "good-account", TransactionType.CREDIT, 20, 1), default);
        await harness.Processor.ProcessAvailableAsync(default);

        Assert.True(invalid.IsInvalid);
        Assert.NotNull(invalid.Message);
        Assert.False(valid.IsInvalid);
        Assert.Equal("good", (await harness.Db.LedgerEntries.SingleAsync()).TransactionId);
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
        Assert.Empty(await harness.Db.LedgerEntries.ToListAsync());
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
        var invalid = await harness.Service.SubmitAsync(Request("TXN-2004", "REQ-4", "ACC-202", TransactionType.DEBIT, -10, 4), default);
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
        var controller = new TransactionsController(new TransactionServiceInput(harness.Service), harness.Service);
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
    public async Task Alternative_input_can_replace_registered_adapter_without_changing_controller()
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
        var alternativeInput = new SubstituteTransactionInput(new SubmissionResult(acceptedTransaction, false, false, null));
        var registrations = new ServiceCollection();
        registrations.AddApplication();
        registrations.Replace(ServiceDescriptor.Singleton<ITransactionInput>(alternativeInput));
        using var provider = registrations.BuildServiceProvider();
        var selectedInput = provider.GetRequiredService<ITransactionInput>();
        var controller = new TransactionsController(selectedInput, harness.Service);
        using var cancellationSource = new CancellationTokenSource();

        var result = await controller.Submit(request, cancellationSource.Token);

        Assert.Same(alternativeInput, selectedInput);
        Assert.Same(request, alternativeInput.ReceivedRequest);
        Assert.Equal(cancellationSource.Token, alternativeInput.ReceivedCancellationToken);
        Assert.IsType<AcceptedAtActionResult>(result);
        Assert.Empty(await harness.Db.Transactions.ToListAsync());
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

        public TestHarness(ITransientFailureSimulator? failureSimulator = null, int maxRetries = 1, Dictionary<string, string?>? initialSequences = null)
        {
            _connection.Open();
            _failureSimulator = failureSimulator ?? new FailNTimesSimulator(0);
            var settings = new Dictionary<string, string?>
            {
                ["TransactionProcessing:MaxRetryAttempts"] = maxRetries.ToString(),
                ["TransactionProcessing:RetryBaseDelayMilliseconds"] = "0"
            };
            if (initialSequences is not null)
                foreach (var pair in initialSequences) settings[pair.Key] = pair.Value;
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
            Db = CreateDbContext();
            Db.Database.EnsureCreated();
        }

        public ApplicationDbContext Db { get; private set; }
        public ITransactionService Service => CreateService(Db);
        public TransactionProcessor Processor => new(
            new TransactionRepository(Db),
            new TransactionExecutionStore(Db, _failureSimulator, new RetryService(_configuration), NullLogger<TransactionExecutionStore>.Instance),
            new RetryService(_configuration),
            NullLogger<TransactionProcessor>.Instance);

        public ApplicationDbContext CreateDbContext() => new(_options);

        public ITransactionService CreateService(ApplicationDbContext db) => new TransactionService(
            new TransactionRepository(db), new TransactionValidationService(), new IdempotencyService(),
            _configuration, NullLogger<TransactionService>.Instance);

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

    private sealed class SubstituteTransactionInput(SubmissionResult result) : ITransactionInput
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
