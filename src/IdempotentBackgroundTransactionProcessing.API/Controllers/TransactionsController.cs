using IdempotentBackgroundTransactionProcessing.DTOs;
using IdempotentBackgroundTransactionProcessing.Interfaces;
using IdempotentBackgroundTransactionProcessing.Services;
using Microsoft.AspNetCore.Mvc;

namespace IdempotentBackgroundTransactionProcessing.Controllers;

[ApiController]
[Route("api/transactions")]
public sealed class TransactionsController(ITransactionInput input, ITransactionService service) : ControllerBase
{
    [HttpPost("Submit")]
    [ProducesResponseType(typeof(TransactionResponseDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Submit(TransactionRequestDto request, CancellationToken cancellationToken)
    {
        var result = await input.SubmitAsync(request, cancellationToken);
        if (result.IsInvalid) return BadRequest(new { error = result.Message });
        if (result.IsConflict) return Conflict(new { error = result.Message });
        if (result.IsDuplicate)
            return Ok(new { duplicate = true, message = result.Message, transaction = result.Transaction is null ? null : TransactionService.ToResponse(result.Transaction) });

        var response = TransactionService.ToResponse(result.Transaction!);

        return AcceptedAtAction(nameof(GetById), new { id = response.TransactionId }, response);
    }

    [HttpGet("GetAll")]
    [ProducesResponseType(typeof(IReadOnlyList<TransactionResponseDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<TransactionResponseDto>>> GetAll(CancellationToken cancellationToken)
    {
        var transactions = await service.GetAllAsync(cancellationToken);
        return Ok(transactions.Select(TransactionService.ToResponse).ToArray());
    }

    [HttpGet("summary")]
    [ProducesResponseType(typeof(TransactionSummaryDto), StatusCodes.Status200OK)]
    public Task<TransactionSummaryDto> GetSummary(CancellationToken cancellationToken) => service.GetSummaryAsync(cancellationToken);

    [HttpGet("pending")]
    [ProducesResponseType(typeof(IReadOnlyList<PendingTransactionDto>), StatusCodes.Status200OK)]
    public Task<IReadOnlyList<PendingTransactionDto>> GetPending(CancellationToken cancellationToken) => service.GetPendingAsync(cancellationToken);

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(TransactionResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TransactionResponseDto>> GetById(string id, CancellationToken cancellationToken)
    {
        var transaction = await service.GetAsync(id, cancellationToken);
        return transaction is null ? NotFound() : Ok(TransactionService.ToResponse(transaction));
    }
}
