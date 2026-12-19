using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IdempotentBackgroundTransactionProcessing.Services;

public sealed class TransactionService(
    ITransactionRepository repository,
    TransactionValidationService validation,
    IdempotencyService idempotency,
    IConfiguration configuration,
    ILogger<TransactionService> logger) : ITransactionService
{
    private static readonly SemaphoreSlim SubmissionGate = new(1, 1);

    public async Task<SubmissionResult> SubmitAsync(TransactionRequestDto request, CancellationToken cancellationToken)
    {
        await SubmissionGate.WaitAsync(cancellationToken);
        try
        {
            return await SubmitCoreAsync(request, cancellationToken);
        }
        finally
        {
            SubmissionGate.Release();
        }
    }

    private async Task<SubmissionResult> SubmitCoreAsync(TransactionRequestDto request, CancellationToken cancellationToken)
    {
        var validationError = validation.Validate(request);
        if (validationError is not null)
        {
            logger.LogWarning("Transaction rejected by validation. TransactionId: {TransactionId}; Reason: {Reason}", request.TransactionId, validationError);
            return new SubmissionResult(null, false, false, validationError, IsInvalid: true);
        }

        var byTransactionId = await repository.FindByTransactionIdAsync(request.TransactionId, cancellationToken);
        var byRequestId = await repository.FindByRequestIdAsync(request.RequestId, cancellationToken);
        if (byTransactionId is not null && byRequestId is not null && byTransactionId.Id != byRequestId.Id)
        {
            return new SubmissionResult(null, false, true, "TransactionId and RequestId refer to different existing transactions.");
        }
        var existing = byTransactionId ?? byRequestId;
        if (existing is not null)
        {
            var sameBusinessPayload = idempotency.HasSameBusinessPayload(existing, request);
            var isSameBusinessTransaction = sameBusinessPayload && (byTransactionId is not null || byRequestId is not null);
            var reason = sameBusinessPayload ? "Repeated business transaction." : "Identifier reused with a conflicting payload.";
            if (isSameBusinessTransaction)
            {
                await repository.RecordDuplicateAsync(new DuplicateRequest
                {
                    IncomingTransactionId = request.TransactionId,
                    IncomingRequestId = request.RequestId,
                    OriginalTransactionId = existing.TransactionId,
                    Reason = reason
                }, cancellationToken);
                logger.LogInformation("Duplicate transaction detected. TransactionId: {TransactionId}; OriginalTransactionId: {OriginalTransactionId}", request.TransactionId, existing.TransactionId);
                return new SubmissionResult(existing, true, false, reason);
            }

            logger.LogWarning("Conflicting transaction identifiers rejected. TransactionId: {TransactionId}; RequestId: {RequestId}", request.TransactionId, request.RequestId);
            return new SubmissionResult(existing, false, true, reason);
        }

        var account = await repository.GetAccountAsync(request.AccountId, cancellationToken);
        Account? newAccount = null;
        if (account is null)
        {
            var initialSequence = configuration.GetValue<int?>($"TransactionProcessing:InitialSequences:{request.AccountId}") ?? 1;
            if (initialSequence <= 0) throw new InvalidOperationException($"Configured initial sequence for account '{request.AccountId}' must be positive.");
            newAccount = new Account
            {
                AccountId = request.AccountId,
                Balance = 0,
                Currency = request.Currency.ToUpperInvariant(),
                NextSequenceNumber = initialSequence
            };
            account = newAccount;
        }
        else if (!string.Equals(account.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return new SubmissionResult(null, false, false, "Transaction currency does not match the account currency.", IsInvalid: true);
        }

        var transaction = new Transaction
        {
            TransactionId = request.TransactionId,
            RequestId = request.RequestId,
            AccountId = request.AccountId,
            TransactionType = request.TransactionType!.Value,
            Amount = request.Amount,
            Currency = request.Currency.ToUpperInvariant(),
            SequenceNumber = request.SequenceNumber,
            OriginalTransactionId = request.OriginalTransactionId
        };
        var conflict = await repository.PersistSubmissionAsync(transaction, newAccount, cancellationToken);
        if (conflict is not null)
        {
            if (idempotency.HasSameBusinessPayload(conflict, request))
            {
                await repository.RecordDuplicateAsync(new DuplicateRequest
                {
                    IncomingTransactionId = request.TransactionId,
                    IncomingRequestId = request.RequestId,
                    OriginalTransactionId = conflict.TransactionId,
                    Reason = "Repeated business transaction."
                }, cancellationToken);
                return new SubmissionResult(conflict, true, false, "Repeated business transaction.");
            }
            return new SubmissionResult(conflict, false, true, "Identifier or account sequence is already in use.");
        }

        logger.LogInformation("Transaction received. TransactionId: {TransactionId}; SequenceNumber: {SequenceNumber}", transaction.TransactionId, transaction.SequenceNumber);
        return new SubmissionResult(transaction, false, false, null);
    }

    public Task<Transaction?> GetAsync(string transactionId, CancellationToken cancellationToken) => repository.GetByTransactionIdAsync(transactionId, cancellationToken);
    public Task<IReadOnlyList<Transaction>> GetAllAsync(CancellationToken cancellationToken) => repository.GetAllAsync(cancellationToken);

    public async Task<IReadOnlyList<PendingTransactionDto>> GetPendingAsync(CancellationToken cancellationToken)
    {
        var pending = await repository.GetPendingAsync(cancellationToken);
        var result = new List<PendingTransactionDto>(pending.Count);
        foreach (var transaction in pending)
        {
            var account = await repository.GetAccountAsync(transaction.AccountId, cancellationToken);
            var expected = account?.NextSequenceNumber ?? 1;
            var response = ToResponse(transaction);
            result.Add(new PendingTransactionDto(response, expected, transaction.SequenceNumber > expected ? expected : null));
        }
        return result;
    }

    public Task<TransactionSummaryDto> GetSummaryAsync(CancellationToken cancellationToken) => repository.GetSummaryAsync(cancellationToken);

    public static TransactionResponseDto ToResponse(Transaction transaction) => new(
        transaction.TransactionId, transaction.RequestId, transaction.AccountId, transaction.TransactionType,
        transaction.Amount, transaction.Currency, transaction.SequenceNumber, transaction.Status,
        transaction.CreatedAt, transaction.ProcessedAt, transaction.RetryCount, transaction.FailureReason);
}
