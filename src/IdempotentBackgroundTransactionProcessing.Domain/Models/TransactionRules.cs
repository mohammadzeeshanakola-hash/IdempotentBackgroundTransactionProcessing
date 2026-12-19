using System.Text.RegularExpressions;

namespace IdempotentBackgroundTransactionProcessing.Models;

public static partial class TransactionRules
{
    [GeneratedRegex("^[A-Za-z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();

    public static string? ValidateRequest(
        string? transactionId,
        string? requestId,
        string? accountId,
        TransactionType? transactionType,
        decimal amount,
        string? currency,
        int sequenceNumber,
        string? originalTransactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId)) return "TransactionId is required.";
        if (string.IsNullOrWhiteSpace(requestId)) return "RequestId is required.";
        if (string.IsNullOrWhiteSpace(accountId)) return "AccountId is required.";
        if (transactionType is null || !Enum.IsDefined(transactionType.Value)) return "TransactionType is invalid.";
        if (amount <= 0) return "Amount must be greater than zero.";
        if (string.IsNullOrWhiteSpace(currency) || !CurrencyPattern().IsMatch(currency)) return "Currency must be a three-letter ISO-style code.";
        if (sequenceNumber <= 0) return "SequenceNumber must be positive.";
        if (transactionType == TransactionType.REVERSAL && string.IsNullOrWhiteSpace(originalTransactionId)) return "A reversal must reference its original transaction.";
        return null;
    }
}
