using ChessMvp.Domain.Entities;

namespace ChessMvp.Domain.Services;

public interface IGameService
{
    /// <summary>
    /// Creates a new game. <paramref name="opponentMode"/> discriminates how the second seat
    /// of the game is filled: <see cref="OpponentMode.Human"/> leaves the game
    /// <see cref="GameStatus.WaitingForPlayer2"/> until a second player joins, while
    /// <see cref="OpponentMode.Computer"/> seats the AI opponent on Black immediately — its
    /// slot token is minted at creation and the game is active right away.
    /// Defaults to <see cref="OpponentMode.Human"/>, the pre-existing two-player behavior,
    /// so callers written before the discriminator existed are unaffected.
    /// </summary>
    Task<Game> CreateGameAsync(OpponentMode opponentMode = OpponentMode.Human);

    Task<Game> JoinGameAsync(Guid gameId);

    Task<Game> GetGameAsync(Guid gameId);

    Task<Game> SubmitMoveAsync(
        Guid gameId,
        Guid slotToken,
        string fromSquare,
        string toSquare,
        PromotionPieceType? promotion);

    Task<IReadOnlyList<Move>> GetMoveHistoryAsync(Guid gameId);
}
