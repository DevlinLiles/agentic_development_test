using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Exceptions;

namespace ChessMvp.Domain.Services;

public sealed class GameService : IGameService
{
    private readonly IGameRepository _repository;
    private readonly IChessRulesEngine _rulesEngine;
    private readonly IGameNotifier? _notifier;
    private readonly IChessAi? _chessAi;

    public GameService(
        IGameRepository repository,
        IChessRulesEngine rulesEngine,
        IGameNotifier? notifier = null,
        IChessAi? chessAi = null)
    {
        _repository = repository;
        _rulesEngine = rulesEngine;
        _notifier = notifier;
        _chessAi = chessAi;
    }

    public async Task<Game> CreateGameAsync(OpponentMode opponentMode = OpponentMode.Human)
    {
        var now = DateTime.UtcNow;
        var game = new Game
        {
            Id = Guid.NewGuid(),
            WhiteSlotToken = Guid.NewGuid(),
            BlackSlotToken = null,
            CurrentFen = ChessConstants.StartingFen,
            Turn = PlayerColor.White,
            Status = GameStatus.WaitingForPlayer2,
            HalfmoveClock = 0,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        // Computer mode seats the server-side AI opponent on Black. Its slot token is minted here
        // — nobody can ever join that seat through the shareable link — and the game goes straight
        // to Active, skipping the WaitingForPlayer2 phase entirely. The Human path above is left
        // untouched: it still leaves Black empty and WaitingForPlayer2 for a second player.
        if (opponentMode == OpponentMode.Computer)
        {
            game.OpponentMode = OpponentMode.Computer;
            game.BlackSlotToken = Guid.NewGuid();
            game.Status = GameStatus.Active;
        }

        await _repository.AddAsync(game);
        await _repository.SaveChangesAsync();

        return game;
    }

    public async Task<Game> JoinGameAsync(Guid gameId)
    {
        var game = await _repository.GetByIdAsync(gameId) ?? throw new GameNotFoundException(gameId);

        // A computer-mode game's Black seat is owned by the AI opponent, so joining is never
        // possible. This guard is keyed on the OpponentMode discriminator ALONE and deliberately
        // runs before — and independently of — the BlackSlotToken/Status inspection below: no
        // other state check gates the 409, so the discriminator alone decides. Legacy rows that
        // predate the column read back as null, which normalizes to Human (the pre-existing
        // two-player behavior) and keeps joining normally.
        if (game.OpponentMode == OpponentMode.Computer)
        {
            throw new GameNotActiveException("This game is against the computer opponent and cannot be joined by another player.");
        }

        if (game.BlackSlotToken is not null || game.Status != GameStatus.WaitingForPlayer2)
        {
            throw new GameNotActiveException("This game already has two players or is no longer accepting joins.");
        }

        game.BlackSlotToken = Guid.NewGuid();
        game.Status = GameStatus.Active;
        game.UpdatedUtc = DateTime.UtcNow;

        await _repository.SaveChangesAsync();

        if (_notifier is not null)
        {
            await _notifier.NotifyGameUpdatedAsync(game);
        }

        return game;
    }

    public async Task<Game> GetGameAsync(Guid gameId) =>
        await _repository.GetByIdWithMovesAsync(gameId) ?? throw new GameNotFoundException(gameId);

    public async Task<Game> SubmitMoveAsync(
        Guid gameId,
        Guid slotToken,
        string fromSquare,
        string toSquare,
        PromotionPieceType? promotion)
    {
        var game = await _repository.GetByIdWithMovesAsync(gameId) ?? throw new GameNotFoundException(gameId);

        var resolvedColor = ResolveSlotToken(game, slotToken);

        if (game.Status != GameStatus.Active)
        {
            throw new GameNotActiveException("This game is not currently active.");
        }

        if (resolvedColor != game.Turn)
        {
            throw new NotYourTurnException();
        }

        if (_rulesEngine.IsPromotionMove(game.CurrentFen, fromSquare, toSquare) && promotion is null)
        {
            throw new PromotionRequiredException();
        }

        ApplyMove(game, resolvedColor, fromSquare, toSquare, promotion);

        // The computer opponent answers synchronously and in-service, inside the same request as
        // the human's ply: the reply is chosen and applied here, BEFORE the single save below, so
        // exactly one SaveChangesAsync makes both moves durable and exactly one post-reply
        // notification reflects the completed exchange rather than two half-updates. Every guard
        // lives in ApplyComputerReply, so a human-mode game — or any state the AI must not answer
        // — falls straight through to the untouched save-and-notify path below.
        ApplyComputerReply(game);

        await _repository.SaveChangesAsync();

        if (_notifier is not null)
        {
            await _notifier.NotifyGameUpdatedAsync(game);
        }

        return game;
    }

    public async Task<IReadOnlyList<Move>> GetMoveHistoryAsync(Guid gameId)
    {
        // Confirm the game exists so callers get a 404-mappable exception instead of an empty list.
        _ = await _repository.GetByIdAsync(gameId) ?? throw new GameNotFoundException(gameId);

        return await _repository.GetMovesAsync(gameId);
    }

    /// <summary>
    /// Plays the computer opponent's reply on Black, synchronously and in-service, immediately
    /// after the human's ply has been applied but before the caller persists anything.
    /// <para>
    /// The reply is conditional on ALL of the following holding in the position the human's ply
    /// just produced; if any single one fails, nothing happens — the AI is never consulted, no
    /// extra ply is applied, and the caller saves/notifies exactly as it would for a human-only
    /// move:
    /// </para>
    /// <list type="number">
    /// <item>the game is a <see cref="OpponentMode.Computer"/> game, i.e. Black is the server-side
    /// AI's seat and not a second human's;</item>
    /// <item>the game is still <see cref="GameStatus.Active"/> — a human ply that delivered
    /// checkmate, stalemate, or the fifty-move draw has already ended the game, and there is
    /// nothing left to answer;</item>
    /// <item>it is now Black's turn, i.e. the human just played White's ply, so the reply is
    /// genuinely owed to the AI's own color rather than to the human again;</item>
    /// <item>an <see cref="IChessAi"/> is wired in. A caller that constructs the service without
    /// one keeps the pure human-vs-human behavior.</item>
    /// </list>
    /// <para>
    /// When the guards pass, <see cref="IChessAi.ChooseMove"/> is consulted EXACTLY ONCE for the
    /// position the human's ply produced, and a non-null choice is applied through the same
    /// <see cref="ApplyMove"/> path as any other ply — one shared code path for validation, move
    /// recording, and outcome settlement. A <see langword="null"/> choice is the seam's fail-empty
    /// answer ("no qualifying move"); it is not an error, so it simply leaves the human's ply as
    /// the last word and returns without applying anything.
    /// </para>
    /// <para>
    /// This method only mutates in-memory state; persistence and notification stay with the
    /// caller, which is what keeps the human ply plus reply on a single
    /// <see cref="IGameRepository.SaveChangesAsync"/> and a single post-reply notification.
    /// </para>
    /// </summary>
    private void ApplyComputerReply(Game game)
    {
        if (game.OpponentMode != OpponentMode.Computer)
        {
            return;
        }

        if (game.Status != GameStatus.Active)
        {
            return;
        }

        if (game.Turn != PlayerColor.Black)
        {
            return;
        }

        if (_chessAi is null)
        {
            return;
        }

        // Exactly one consultation: the AI sees the position the human's ply produced and answers
        // for its own color (Black), which the guards have just established is the side to move.
        var chosen = _chessAi.ChooseMove(game.CurrentFen, PlayerColor.Black);

        if (chosen is null)
        {
            return;
        }

        ApplyMove(game, PlayerColor.Black, chosen.FromSquare, chosen.ToSquare, chosen.Promotion);
    }

    /// <summary>
    /// Applies a single ply to the in-memory game state: asks the rules engine to validate and
    /// resolve the move, advances the board/turn/halfmove clock, records the move entity, and
    /// settles the game-ending outcome (checkmate, stalemate, fifty-move draw). This is purely a
    /// state mutation — persistence (<see cref="IGameRepository.SaveChangesAsync"/>) and any
    /// notification remain the caller's responsibility, so the ply is not durable until the caller
    /// saves.
    /// </summary>
    private void ApplyMove(
        Game game,
        PlayerColor resolvedColor,
        string fromSquare,
        string toSquare,
        PromotionPieceType? promotion)
    {
        var result = _rulesEngine.TryApplyMove(game.CurrentFen, resolvedColor, fromSquare, toSquare, promotion);

        if (!result.IsLegal)
        {
            throw new IllegalMoveException($"Move {fromSquare}-{toSquare} is not legal: {result.FailureReason}.");
        }

        var now = DateTime.UtcNow;
        var nextMoveNumber = (game.Moves.Count == 0 ? 0 : game.Moves.Max(m => m.MoveNumber)) + 1;

        game.CurrentFen = result.ResultingFen!;
        game.Turn = resolvedColor == PlayerColor.White ? PlayerColor.Black : PlayerColor.White;
        game.HalfmoveClock = ParseHalfmoveClock(result.ResultingFen!);
        game.UpdatedUtc = now;

        game.Moves.Add(new Move
        {
            GameId = game.Id,
            MoveNumber = nextMoveNumber,
            PlyColor = resolvedColor,
            San = result.San!,
            FromSquare = fromSquare,
            ToSquare = toSquare,
            PromotionPiece = promotion,
            ResultingFen = result.ResultingFen!,
            IsCheck = result.IsCheck,
            IsCheckmate = result.IsCheckmate,
            CreatedUtc = now,
        });

        if (result.IsCheckmate)
        {
            game.Status = GameStatus.Ended;
            game.Result = resolvedColor == PlayerColor.White ? GameResult.WhiteWins : GameResult.BlackWins;
            game.ResultReason = GameResultReason.Checkmate;
        }
        else if (result.IsStalemate)
        {
            game.Status = GameStatus.Ended;
            game.Result = GameResult.Draw;
            game.ResultReason = GameResultReason.Stalemate;
        }
        else if (result.IsFiftyMoveDraw)
        {
            game.Status = GameStatus.Ended;
            game.Result = GameResult.Draw;
            game.ResultReason = GameResultReason.FiftyMoveRule;
        }
    }

    private static PlayerColor ResolveSlotToken(Game game, Guid slotToken)
    {
        if (game.WhiteSlotToken == slotToken)
        {
            return PlayerColor.White;
        }

        if (game.BlackSlotToken == slotToken)
        {
            return PlayerColor.Black;
        }

        throw new InvalidSlotTokenException();
    }

    /// <summary>
    /// The rules engine already computes the fifty-move-rule counter correctly as part of the
    /// resulting FEN's halfmove-clock field; parsing it back out here avoids reimplementing that
    /// logic in the domain layer.
    /// </summary>
    private static int ParseHalfmoveClock(string fen)
    {
        var fields = fen.Split(' ');
        return fields.Length > 4 && int.TryParse(fields[4], out var halfmoveClock) ? halfmoveClock : 0;
    }
}
