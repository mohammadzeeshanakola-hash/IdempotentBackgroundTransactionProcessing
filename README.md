# Idempotent Background Transaction Processing

A .NET 10 ASP.NET Core Web API that accepts transaction requests, persists them to SQLite, and applies account balance changes asynchronously and idempotently. This project uses a lightweight Clean Architecture approach with a deliberately small set of layers and interview-friendly components.

## Project overview

The API acknowledges valid requests after durable persistence. A `BackgroundService` reads pending work and processes each account in sequence order. Database uniqueness constraints and a single atomic database transaction protect the ledger and account balance from duplicate effects. Requests arriving ahead of their account's next expected sequence remain pending until the gap is filled.

## Technologies

- C# / ASP.NET Core Web API on .NET 10
- Entity Framework Core 10 and SQLite
- `BackgroundService`, dependency injection, async APIs, and structured `ILogger` logging
- OpenAPI document generation via `Microsoft.AspNetCore.OpenApi`
- xUnit and SQLite-backed integration tests

## Architecture

- **API:** `src/IdempotentBackgroundTransactionProcessing.API/` — HTTP endpoints, composition root, OpenAPI, and environment configuration.
- **Application:** `src/IdempotentBackgroundTransactionProcessing.Application/` — DTOs, interfaces, transaction submission, processing-loop/order orchestration, idempotency, and retry policy. Database writes go through Application-owned repository/execution interfaces.
- **Domain:** `src/IdempotentBackgroundTransactionProcessing.Domain/` — transaction/account/ledger models, enums, and domain validation rules. It has no project dependencies.
- **Infrastructure:** `src/IdempotentBackgroundTransactionProcessing.Infrastructure/` — EF Core/SQLite, repository implementations, atomic transaction executor, migrations, transient failure simulator, and hosted worker.
- **Tests:** `tests/IdempotentBackgroundTransactionProcessing.Tests/` — preserved SQLite-backed xUnit integration tests.

Dependencies point inward: Application → Domain; Infrastructure → Application and Domain; API → Application and Infrastructure. Domain references no other project.

### Replaceable transaction input

The API controller submits through the Application-owned `ITransactionInput` boundary. `ValidatingTransactionInput` applies the shared transaction rules before dispatching to the replaceable `ITransactionInputAdapter`; invalid requests never reach an adapter or persistence. The default `TransactionServiceInput` adapter delegates valid requests to `ITransactionService`, which handles idempotency and persistence. `AddApplication()` registers both the validation boundary and default adapter. To replace the ingestion implementation (for example, with a queue or batch source), replace the `ITransactionInputAdapter` registration rather than `ITransactionInput`; all supported adapters then remain behind the same validation boundary. `ITransactionSource` remains separate and retrieves persisted, ready work for the background processing loop.

## Project structure

```text
src/
  IdempotentBackgroundTransactionProcessing.API/
    Controllers/TransactionsController.cs
    Program.cs
    appsettings*.json
    Properties/launchSettings.json
  IdempotentBackgroundTransactionProcessing.Application/
    DTOs/ Interfaces/ Services/ DependencyInjection.cs
    Interfaces/ITransactionInput.cs        Replaceable request-ingestion boundary
    Services/TransactionServiceInput.cs    Default API-to-application adapter
    Services/TransactionProcessor.cs       Processing loop and ordering orchestration
  IdempotentBackgroundTransactionProcessing.Domain/
    Models/ TransactionRules.cs
  IdempotentBackgroundTransactionProcessing.Infrastructure/
    Data/ApplicationDbContext.cs
    Data/Migrations/               Existing SQLite migration and snapshot
    Repositories/ Services/TransactionExecutionStore.cs
    BackgroundWorkers/ DependencyInjection.cs
tests/IdempotentBackgroundTransactionProcessing.Tests/
README.md
IdempotentBackgroundTransactionProcessing.slnx
```

The original weather forecast scaffold remains untouched.

## Database design

EF Core creates `Transactions`, `Accounts`, `LedgerEntries`, and `DuplicateRequests`. `DuplicateRequests` stores duplicate submissions separately so duplicate counts survive process restarts without creating a second business transaction row.

Important constraints and indexes:

- Unique `TransactionId` and unique `RequestId` on `Transactions`.
- Unique `(AccountId, SequenceNumber)` to prevent two accepted transactions occupying the same account sequence.
- Unique ledger `TransactionId` to enforce one ledger effect per transaction.
- A filtered unique index permits at most one **processed** reversal per original transaction.
- A status/retry/created-time index helps locate pending work.

`Database.MigrateAsync()` applies the checked-in migration during application startup. SQLite timestamps are stored as ordered integer values so retry-time comparisons and time ordering translate correctly.

## Idempotency and duplicate handling

A transaction ID or request ID already associated with the same business payload is acknowledged as a duplicate and recorded in `DuplicateRequests`; it is not enqueued again. Reusing an identifier with changed business fields returns HTTP 409. Request ID and transaction ID remain separate idempotency keys. Database unique indexes are the durable guard; a process-local semaphore also serializes API submissions within one process. Duplicate detection is not based solely on memory.

A successful processing attempt updates transaction status, account balance/sequence, and ledger entry in one SQLite transaction. If an attempt fails, the transaction is rolled back or no business writes are made. A retry therefore cannot partially apply an account effect.

Duplicate submissions are handled without changing the original transaction status, including while it is pending, in `PROCESSING`, in `RETRY_PENDING`, or in a terminal `PROCESSED`/`FAILED` state. They are recorded in `DuplicateRequests` and return HTTP 200 for an exact replay. A reused TransactionId or RequestId with conflicting business fields returns HTTP 409. Concurrent conflicting submissions are resolved by the unique TransactionId/RequestId/sequence constraints and one process-local submission gate; SQLite alone is not a distributed multi-instance coordination mechanism.

## Out-of-order processing and sequence initialization

Each account stores `NextSequenceNumber`. A newly observed account starts at the configured value in `TransactionProcessing:InitialSequences`; unspecified accounts start at sequence 1. For example, `ACC-203` is configured with initial sequence 5 for the supplied sample. The configured initial value is used only when the account row is first created. Once created, the persisted account value is authoritative; changing configuration does not silently reset an account's sequence.

A transaction with a sequence greater than the next expected sequence remains pending. `GET /api/transactions/pending` reports the expected and missing sequence number. Once the missing transaction arrives and is processed, the worker continues in sequence order. Transactions are ordered independently for each account, and the worker may process an account once its own missing sequence arrives while another account remains blocked.

A terminal failure is currently treated as a consumed sequence: `NextSequenceNumber` is advanced and later accepted transactions can follow it. This avoids permanent blocking but can leave a gap that requires reconciliation or explicit reissue. Invalid input rejected by validation is not persisted and does not consume a sequence. A business-invalid but otherwise accepted sequence (for example, an unaffordable debit) is marked failed and consumes that sequence. Production recovery should provide an operator-visible replay/reconciliation workflow rather than silently rewriting sequence history.

`REVERSAL` is supported only with an `OriginalTransactionId`. The original must already be processed, belong to the same account, match amount and currency, and not already have a successful reversal. Reversals of reversals are rejected.

## Background processing and recovery

POST requests persist work in SQLite before returning HTTP 202. The hosted worker creates a scoped processor on each polling cycle and reads durable `RECEIVED`, recoverable `PROCESSING`, and due `RETRY_PENDING` records. Pending work therefore survives application and service recreation: `RETRY_PENDING`, `RetryCount`, and `NextAttemptAt` are stored in SQLite. The test suite verifies that state by disposing and recreating DbContexts/services over a temporary database; it does not simulate a full operating-system process restart. Cancellation is passed to processing operations and delays. A worker-cycle exception is logged and a later polling cycle can continue; cancellation during processing or delay stops the worker gracefully.

A failure on one account does not block eligible work for another account: processing continues across the pending batch, while later sequences for the failed account remain subject to that account's own sequence/retry state. The default worker is one hosted service in one application process. It is not a distributed queue and does not implement cross-instance leasing. SQLite is appropriate for this single-instance demonstration but is not evidence of multi-instance coordination; production concurrency would need a server database and an explicit lease/claim strategy.

## Retry behavior

`RetryService` applies configurable `TransactionProcessing:MaxRetryAttempts` and exponential delay `TransactionProcessing:RetryBaseDelayMilliseconds × 2^(failure count - 1)`. `RetryCount` counts failed attempts, not total attempts. The configured maximum is the number of retries allowed after the original attempt; exhaustion occurs when `RetryCount` exceeds that maximum. For example, a deterministic simulator configured for two failures with `MaxRetryAttempts` set to at least 2 persists `RETRY_PENDING` with counts 1 and 2, then succeeds on the third processing attempt. `RetryCount` and `NextAttemptAt` are persisted. A failed attempt does not create a ledger entry or change the balance. After exhaustion, the transaction is marked `FAILED`, the sequence is consumed, and no ledger/balance effect is written.

For assessment/demo purposes, `appsettings.Development.json` configures one simulated transient failure for `TXN-2005`. `TransactionProcessing:SimulatedTransientFailures` is an object keyed by transaction ID with a positive integer number of deterministic failures; the configured singleton decrements the in-memory counter, and an absent/empty section disables simulation. This is a test/demo hook, not a production fault detector; `appsettings.json` does not enable it. Remove the development setting in production deployments. The simulator state itself is not persisted across process restarts, while transaction retry state is.

Failure categories are intentionally lightweight: request validation failures are rejected before persistence; accepted business-rule failures are recorded as terminal `FAILED`; the simulator returns a controlled Boolean transient result; `DbUpdateException` and other exceptions escaping a worker cycle are logged and the next poll is attempted. The current implementation does not classify real database/network exceptions into retryable versus permanent transaction failures. A production adapter should apply an explicit, bounded classification policy rather than retrying every exception indiscriminately.

## Logging

Structured logs include transaction processing started/completed, missing sequence, retry scheduling, retry exhaustion, and worker-cycle exceptions. Retry scheduling records `TransactionId`, `RetryCount`, and `DelayMilliseconds`; failure/exhaustion records the transaction identifier and count. Tests assert structured properties rather than relying only on rendered message text. Account/customer details and balances are not logged. Avoid enabling verbose EF SQL logging in environments containing sensitive data.

## API endpoints

| Method | Route | Behavior |
|---|---|---|
| `POST` | `/api/transactions` | Validate and persist; responds 202, 200 for duplicate, 400 for invalid input, or 409 for conflicting identifiers/sequence. |
| `GET` | `/api/transactions` | List unique transaction records. |
| `GET` | `/api/transactions/{id}` | Get a transaction by transaction ID. |
| `GET` | `/api/transactions/summary` | Return processing counts. |
| `GET` | `/api/transactions/pending` | List pending work and missing sequence details. |

In Development, the OpenAPI document is available at `/openapi/v1.json`. The project generates OpenAPI; it does not include a separate interactive Swagger UI package.

### Processing summary definitions

- `TotalReceived`: unique transaction records durably accepted (validation rejects and duplicate submissions are excluded).
- `TotalProcessed`: unique transactions in `PROCESSED` status.
- `TotalDuplicates`: duplicate submission records, not unique business transaction rows.
- `TotalFailed`: accepted unique transactions whose processing ultimately failed. Validation rejects are returned as 400 and are not stored.
- `TotalRetries`: persisted failed-attempt count summed over accepted transactions, including failures that ultimately exhausted retries.
- `TotalPending`: accepted transactions in `RECEIVED`, `PROCESSING`, or `RETRY_PENDING` status.

### Sample request

```json
{
  "transactionId": "TXN-2001",
  "requestId": "REQ-1",
  "accountId": "ACC-201",
  "transactionType": "credit",
  "amount": 100,
  "currency": "INR",
  "sequenceNumber": 1
}
```

Submit the supplied sample transactions in any order: `TXN-2002` debit 40 at sequence 2; `TXN-2001` credit 100 at sequence 1; a repeated `TXN-2002` with request ID `REQ-2-DUP`; `TXN-2003` credit 25 at sequence 3; invalid `TXN-2004` debit -10; and `TXN-2005` credit 500 at configured `ACC-203` sequence 5. The expected final balances are INR 85 for `ACC-201` and INR 500 for `ACC-203`. `TXN-2002` applies once, the negative amount receives HTTP 400, and the Development simulator causes one recorded retry for `TXN-2005` before success.

A PowerShell submission example:

```powershell
$body = @{
  transactionId = 'TXN-2001'; requestId = 'REQ-1'; accountId = 'ACC-201'
  transactionType = 'credit'; amount = 100; currency = 'INR'; sequenceNumber = 1
} | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri 'https://localhost:7000/api/transactions' -ContentType 'application/json' -Body $body
```

Use the actual URL printed by `dotnet run` or your Visual Studio launch profile.

## Setup and migrations

Requirements: .NET 10 SDK/runtime and network access for the first NuGet restore.

```powershell
dotnet restore .\IdempotentBackgroundTransactionProcessing.slnx
dotnet build .\IdempotentBackgroundTransactionProcessing.slnx
dotnet tool install --global dotnet-ef --version 10.0.16
dotnet ef database update --project .\src\IdempotentBackgroundTransactionProcessing.Infrastructure\IdempotentBackgroundTransactionProcessing.Infrastructure.csproj --startup-project .\src\IdempotentBackgroundTransactionProcessing.API\IdempotentBackgroundTransactionProcessing.API.csproj
dotnet run --project .\src\IdempotentBackgroundTransactionProcessing.API\IdempotentBackgroundTransactionProcessing.API.csproj --environment Development
```

The app applies migrations on startup; `dotnet ef database update` is useful for explicit local schema setup. To add future migrations:

```powershell
dotnet ef migrations add DescriptiveMigrationName --project .\src\IdempotentBackgroundTransactionProcessing.Infrastructure\IdempotentBackgroundTransactionProcessing.Infrastructure.csproj --startup-project .\src\IdempotentBackgroundTransactionProcessing.API\IdempotentBackgroundTransactionProcessing.API.csproj --output-dir Data\Migrations
dotnet ef database update --project .\src\IdempotentBackgroundTransactionProcessing.Infrastructure\IdempotentBackgroundTransactionProcessing.Infrastructure.csproj --startup-project .\src\IdempotentBackgroundTransactionProcessing.API\IdempotentBackgroundTransactionProcessing.API.csproj
```

SQLite defaults to `Data Source=transactions.db`. Override the connection with `ConnectionStrings__DefaultConnection` in the environment rather than committing secrets or production database files.

## Tests

```powershell
dotnet test .\IdempotentBackgroundTransactionProcessing.slnx
```

The xUnit tests use SQLite and cover credits/debits, transaction/request duplicates, conflicting payloads, ordering and missing sequences, validation, transient retries and exhaustion, no duplicate ledger/balance effects, restart recovery, concurrent duplicate submissions, configured initial sequences, reversals, and the supplied sample result.

## Production considerations and limitations

This assessment implementation is not a production banking service. Recommended next steps include:

- Move to SQL Server or PostgreSQL and use provider-appropriate row-level locks/optimistic concurrency tokens.
- Use a durable distributed queue/outbox and explicit worker leases for multi-instance processing; add cross-instance account/sequence locking.
- Add dead-letter handling and operational replay procedures for exhausted transactions.
- Add metrics, tracing, dashboards, alerts, health checks, and operational runbooks.
- Add authentication, authorization, request signing/rate limits, and audit controls.
- Store secrets with a managed secret provider; configure TLS and secure key rotation.
- Define database backups, restore drills, retention, and disaster recovery objectives.
- For horizontal scaling, partition by account and coordinate sequence ownership; do not assume SQLite file locking provides distributed coordination.
- Disable the development failure simulator and replace it with explicit transient exception classification and production retry policy.

SQLite permits limited concurrent writers and is intended here for a single local instance. The unique constraints protect idempotency, but multiple application instances require a production database and explicit concurrency/locking strategy.

## Security considerations

No authentication or authorization is implemented. Do not expose the service to untrusted networks or send real account/customer data. SQLite contains operational data in a local file; secure access, backups, and deletion are the operator's responsibility. The API validates the shape and business constraints described above but does not implement account ownership authorization, fraud checks, or financial compliance controls.

## AI-assisted development usage

AI assistance was used to scaffold and iteratively validate implementation structure and tests. Generated code was reviewed and compiled, and the described behaviors are exercised by the checked-in test suite. AI assistance is not a substitute for security review, financial-domain review, or production validation.

## Assumptions and trade-offs

- Account balance starts at zero when first seen; account opening balances are not seeded.
- Sequence starting points are account-specific configuration applied at first account creation; default is 1.
- Currency is a three-letter code and an account holds one currency; this is shape validation, not a complete ISO registry.
- Business-invalid processing results consume their accepted sequence to avoid blocking later events; transport/schema validation failures are rejected before persistence.
- Duplicate submissions are persisted in a separate audit/count table; only canonical unique transactions are returned by the transaction list.
- A process-local semaphore reduces SQLite submission races in one instance. Database constraints remain the durable source of uniqueness, while multi-instance coordination is a production upgrade.
- `EnsureCreated` is not used; schema evolution is migration-based.

## GitHub submission

Publishing is intentionally not performed. After reviewing the project and creating an empty repository on GitHub, use:

```powershell
Set-Location C:\Users\moham\source\repos\IdempotentBackgroundTransactionProcessing
git init
git add .
git commit -m "Implement idempotent background transaction processing"
git branch -M main
git remote add origin https://github.com/<YOUR-USER>/<YOUR-REPOSITORY>.git
git push -u origin main
```

Replace the repository URL with your own. The `.gitignore` excludes build output, Visual Studio state, local database files, secrets, and temporary artifacts. Do not commit generated test data or credentials.
