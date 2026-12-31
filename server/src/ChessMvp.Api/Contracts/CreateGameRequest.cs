using System.Text.Json.Serialization;
using ChessMvp.Domain.Entities;

namespace ChessMvp.Api.Contracts;

/// <summary>
/// Optional request body for <c>POST /api/games</c>.
/// </summary>
/// <remarks>
/// The single member's wire name is <c>"opponent"</c> — deliberately not
/// <c>"opponentType"</c>, which is a response-only field owned by
/// <see cref="GameStateResponse"/>. A client that sends an <c>opponentType</c> property in the
/// create body is ignored: this DTO has no such member, so the unmapped JSON property is
/// skipped by the shared serializer settings and the server falls back to the
/// <see cref="OpponentMode.Human"/> default. The bound value is handed to the domain service,
/// which stores it as the game's opponent-mode discriminator; the response's
/// <c>opponentType</c> is then mapped from that stored server state and never echoed from
/// the request.
/// </remarks>
public sealed record CreateGameRequest
{
    /// <summary>
    /// How the second seat of the new game is filled ("Human" or "Computer" on the wire,
    /// bound through the shared enum-as-string converter). Defaults to
    /// <see cref="OpponentMode.Human"/> so callers that send no body at all are unchanged.
    /// </summary>
    [JsonPropertyName("opponent")]
    public OpponentMode Opponent { get; init; } = OpponentMode.Human;
}
