using ChessMvp.Domain.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace ChessMvp.Api.Infrastructure;

/// <summary>
/// Maps domain exceptions that escape a controller onto their HTTP equivalents, so that a
/// domain conflict always surfaces as <c>409 Conflict</c> rather than a generic 500. The
/// controllers keep their inline <c>catch</c> blocks where they need to shape a specific
/// response body; this handler is the composition-root safety net that covers every other
/// path through the pipeline (new endpoints, filters, and any exception a controller forgets
/// to catch).
/// <para>
/// Unhandled framework/infrastructure exceptions (e.g. a broken database connection) are
/// deliberately left alone — returning <see langword="false"/> hands them to the default
/// exception handler so the real failure is never masked as a domain error.
/// </para>
/// </summary>
public sealed class DomainExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var mapping = MapOrNull(exception);

        if (mapping is null)
        {
            return false;
        }

        var detail = string.IsNullOrWhiteSpace(exception.Message) ? mapping.Title : exception.Message;

        var problem = new ProblemDetails
        {
            Status = mapping.StatusCode,
            Title = mapping.Title,
            Detail = detail,
            Extensions =
            {
                // Mirrors the `error` discriminator the controllers already use in ErrorResponse
                // payloads, so clients can switch on the same code regardless of which layer
                // translated the exception.
                ["error"] = mapping.ErrorCode,
                ["traceId"] = httpContext.TraceIdentifier,
            },
        };

        httpContext.Response.StatusCode = mapping.StatusCode;
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);

        return true;
    }

    /// <summary>
    /// The single place that decides which HTTP status each domain exception means. Conflicts —
    /// a game that cannot accept a join/move right now, or a lost optimistic-concurrency race —
    /// both map to 409 so callers can retry rather than treat the game as broken.
    /// </summary>
    private static ErrorMapping? MapOrNull(Exception exception) => exception switch
    {
        GameNotFoundException => new(StatusCodes.Status404NotFound, "GameNotFound", "Game not found."),
        GameNotActiveException => new(StatusCodes.Status409Conflict, "GameNotActive", "This game is not currently active."),
        GameStateConflictException => new(StatusCodes.Status409Conflict, "GameStateConflict", "The game state changed before this move could be saved."),
        InvalidSlotTokenException => new(StatusCodes.Status401Unauthorized, "InvalidPlayerToken", "The supplied player token does not match either seat."),
        NotYourTurnException => new(StatusCodes.Status403Forbidden, "NotYourTurn", "It is not this player's turn."),
        PromotionRequiredException => new(StatusCodes.Status400BadRequest, "PromotionRequired", "This move promotes a pawn; a promotion piece is required."),
        IllegalMoveException => new(StatusCodes.Status400BadRequest, "IllegalMove", "The move is not legal in the current position."),
        _ => null,
    };

    private sealed record ErrorMapping(int StatusCode, string ErrorCode, string Title);
}
