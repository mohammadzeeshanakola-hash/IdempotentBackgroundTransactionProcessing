using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdempotentBackgroundTransactionProcessing.Data;
using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.TestHost;

namespace IdempotentBackgroundTransactionProcessing.Tests;

public sealed class TransactionApiIntegrationTests
{
    [Fact]
    public async Task Post_submission_returns_accepted_and_background_worker_processes_persisted_transaction()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();

        using var response = await PostTransactionAsync(client, Request("http-post", "http-request", "http-account", 85, 1));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Equal("http-post", body.RootElement.GetProperty("transactionId").GetString());

        await WaitForProcessedAsync(client, "http-post");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(85m, await db.Accounts.Where(x => x.AccountId == "http-account").Select(x => x.Balance).SingleAsync());
        Assert.Equal(1, await db.LedgerEntries.CountAsync(x => x.TransactionId == "http-post"));
    }

    [Fact]
    public async Task Repeated_post_returns_ok_and_does_not_apply_balance_or_ledger_twice()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        var request = Request("http-duplicate", "http-duplicate-request", "duplicate-account", 40, 1);

        using var firstResponse = await PostTransactionAsync(client, request);
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);
        await WaitForProcessedAsync(client, request.TransactionId);

        using var duplicateResponse = await PostTransactionAsync(client, request);
        Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
        using var duplicateBody = await JsonDocument.ParseAsync(await duplicateResponse.Content.ReadAsStreamAsync());
        Assert.True(duplicateBody.RootElement.GetProperty("duplicate").GetBoolean());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(40m, await db.Accounts.Where(x => x.AccountId == "duplicate-account").Select(x => x.Balance).SingleAsync());
        Assert.Equal(1, await db.LedgerEntries.CountAsync(x => x.TransactionId == request.TransactionId));
        Assert.Equal(1, await db.DuplicateRequests.CountAsync());
    }

    [Fact]
    public async Task Invalid_amount_returns_bad_request_and_is_not_persisted()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();

        using var response = await PostTransactionAsync(client, Request("http-invalid", "invalid-request", "invalid-account", -10, 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(await db.Transactions.AnyAsync(x => x.TransactionId == "http-invalid"));
    }

    public static IEnumerable<object[]> InvalidTransactionPayloads()
    {
        yield return new object[] { "missing TransactionId", """{"requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "empty TransactionId", """{"transactionId":"","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "whitespace TransactionId", """{"transactionId":"   ","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "missing RequestId", """{"transactionId":"t","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "missing AccountId", """{"transactionId":"t","requestId":"r","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "unsupported TransactionType", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"other","amount":10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "zero Amount", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":0,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "negative Amount", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":-10,"currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "missing Amount", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","currency":"INR","sequenceNumber":1}""" };
        yield return new object[] { "invalid Currency", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"US","sequenceNumber":1}""" };
        yield return new object[] { "zero SequenceNumber", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":0}""" };
        yield return new object[] { "negative SequenceNumber", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR","sequenceNumber":-1}""" };
        yield return new object[] { "missing SequenceNumber", """{"transactionId":"t","requestId":"r","accountId":"a","transactionType":"credit","amount":10,"currency":"INR"}""" };
        yield return new object[] { "malformed JSON", """{"transactionId":"t","requestId":}""" };
    }

    [Theory]
    [MemberData(nameof(InvalidTransactionPayloads))]
    public async Task Invalid_transaction_payload_returns_bad_request_without_persisting_or_applying_effects(string scenario, string payload)
    {
        Assert.False(string.IsNullOrWhiteSpace(scenario));
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();

        using var response = await PostRawTransactionAsync(client, payload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await db.Transactions.ToListAsync());
        Assert.Empty(await db.Accounts.ToListAsync());
        Assert.Empty(await db.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Valid_debit_is_accepted_and_updates_balance_once()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        using var creditResponse = await PostTransactionAsync(client, Request("http-debit-funding", "http-debit-funding-request", "http-debit-account", 100, 1));
        Assert.Equal(HttpStatusCode.Accepted, creditResponse.StatusCode);
        await WaitForProcessedAsync(client, "http-debit-funding");

        using var debitResponse = await PostRawTransactionAsync(client, """{"transactionId":"http-debit","requestId":"http-debit-request","accountId":"http-debit-account","transactionType":"debit","amount":40,"currency":"INR","sequenceNumber":2}""");
        Assert.Equal(HttpStatusCode.Accepted, debitResponse.StatusCode);
        await WaitForProcessedAsync(client, "http-debit");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(60m, await db.Accounts.Where(x => x.AccountId == "http-debit-account").Select(x => x.Balance).SingleAsync());
        Assert.Equal(1, await db.LedgerEntries.CountAsync(x => x.TransactionId == "http-debit"));
    }

    [Fact]
    public async Task Get_by_id_returns_transaction_and_unknown_id_returns_not_found()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        using var postResponse = await PostTransactionAsync(client, Request("http-lookup", "lookup-request", "lookup-account", 5, 1));
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);

        using var foundResponse = await client.GetAsync("/api/transactions/http-lookup");
        Assert.Equal(HttpStatusCode.OK, foundResponse.StatusCode);
        using var foundBody = await JsonDocument.ParseAsync(await foundResponse.Content.ReadAsStreamAsync());
        Assert.Equal("http-lookup", foundBody.RootElement.GetProperty("transactionId").GetString());

        using var missingResponse = await client.GetAsync("/api/transactions/no-such-transaction");
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
    }

    [Fact]
    public async Task Get_pending_reports_missing_account_sequence_for_future_transaction()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        using var postResponse = await PostTransactionAsync(client, Request("http-pending", "pending-request", "pending-account", 8, 2));
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);

        using var pendingResponse = await client.GetAsync("/api/transactions/pending");

        Assert.Equal(HttpStatusCode.OK, pendingResponse.StatusCode);
        using var pendingBody = await JsonDocument.ParseAsync(await pendingResponse.Content.ReadAsStreamAsync());
        var pending = Assert.Single(pendingBody.RootElement.EnumerateArray(), x => x.GetProperty("transaction").GetProperty("transactionId").GetString() == "http-pending");
        Assert.Equal(1, pending.GetProperty("expectedSequenceNumber").GetInt32());
        Assert.Equal(1, pending.GetProperty("missingSequenceNumber").GetInt32());
    }

    [Fact]
    public async Task Get_summary_reports_counts_after_http_submission_and_processing()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        using var postResponse = await PostTransactionAsync(client, Request("http-summary", "summary-request", "summary-account", 12, 1));
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);
        await WaitForProcessedAsync(client, "http-summary");

        using var summaryResponse = await client.GetAsync("/api/transactions/summary");

        Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
        using var summaryBody = await JsonDocument.ParseAsync(await summaryResponse.Content.ReadAsStreamAsync());
        Assert.Equal(1, summaryBody.RootElement.GetProperty("totalReceived").GetInt32());
        Assert.Equal(1, summaryBody.RootElement.GetProperty("totalProcessed").GetInt32());
        Assert.Equal(0, summaryBody.RootElement.GetProperty("totalDuplicates").GetInt32());
        Assert.Equal(0, summaryBody.RootElement.GetProperty("totalPending").GetInt32());
    }

    [Fact]
    public async Task Get_all_returns_transactions_submitted_over_http()
    {
        using var factory = new TransactionApiFactory();
        using var client = factory.CreateClient();
        using var postResponse = await PostTransactionAsync(client, Request("http-list", "list-request", "list-account", 3, 1));
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);

        using var listResponse = await client.GetAsync("/api/transactions/GetAll");

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listBody = await JsonDocument.ParseAsync(await listResponse.Content.ReadAsStreamAsync());
        Assert.Contains(listBody.RootElement.EnumerateArray(), x => x.GetProperty("transactionId").GetString() == "http-list");
    }

    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static Task<HttpResponseMessage> PostTransactionAsync(HttpClient client, TransactionRequestDto request) =>
        client.PostAsync("/api/transactions/Submit", JsonContent.Create(request, options: RequestJsonOptions));

    private static Task<HttpResponseMessage> PostRawTransactionAsync(HttpClient client, string payload) =>
        client.PostAsync("/api/transactions/Submit", new StringContent(payload, System.Text.Encoding.UTF8, "application/json"));

    private static TransactionRequestDto Request(string transactionId, string requestId, string accountId, decimal amount, int sequenceNumber) => new()
    {
        TransactionId = transactionId,
        RequestId = requestId,
        AccountId = accountId,
        TransactionType = TransactionType.CREDIT,
        Amount = amount,
        Currency = "INR",
        SequenceNumber = sequenceNumber
    };

    private static async Task WaitForProcessedAsync(HttpClient client, string transactionId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!timeout.IsCancellationRequested)
        {
            using var response = await client.GetAsync($"/api/transactions/{Uri.EscapeDataString(transactionId)}", timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
                if (body.RootElement.GetProperty("status").GetString() == "processed") return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }

        throw new TimeoutException($"Transaction '{transactionId}' was not processed before the test timeout.");
    }

    private sealed class TransactionApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"transaction-api-tests-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        private readonly SqliteConnection _anchorConnection;

        public TransactionApiFactory()
        {
            _anchorConnection = new SqliteConnection(_connectionString);
            _anchorConnection.Open();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TransactionProcessing:PollingIntervalMilliseconds"] = "100"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<ApplicationDbContext>>();
                services.RemoveAll<ApplicationDbContext>();
                services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connectionString));
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) _anchorConnection.Dispose();
        }
    }
}
