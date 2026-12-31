using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Exceptions;
using ChessMvp.Domain.Services;
using NSubstitute;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// The synchronous, in-service computer reply inside <see cref="GameService.SubmitMoveAsync"/>:
/// after the human's ply is applied, and only when the game is a Computer game, is still Active,
/// is now Black's turn, and an <see cref="IChessAi"/> is wired in, the AI is consulted exactly
/// once, its choice is applied through the same ply path, and BOTH moves are persisted by a
/// single save followed by exactly one post-reply notification.
/// <para>
/// Every guard failure must be total: no AI consultation, no extra ply, no extra save, and no
/// extra notification beyond the human ply's own.
/// </para>
/// </summary>
public class GameServiceComputerReplyTests
{
    private static readonly Guid WhiteToken = Guid.NewGuid();
    private static readonly Guid BlackToken = Guid.NewGuid();

    private readonly IGameRepository _repository = Substitute.For<IGameRepository>();
    private readonly IChessRulesEngine _rulesEngine = Substitute.For<IChessRulesEngine>();
    private readonly IGameNotifier _notifier = Substitute.For<IGameNotifier>();
    private readonly IChessAi _chessAi = Substitute.For<IChessAi>();
    private readonly GameService _sut;

    public GameServiceComputerReplyTests()
    {
        _sut = new GameService(_repository, _rulesEngine, _notifier, _chessAi);
    }

    /// <summary>
    /// An Active Computer-mode game at the point where White (the human) is to move.
    /// </summary>
    private static Game NewComputerGame() => new()
    {
        Id = Guid.NewGuid(),
        WhiteSlotToken = WhiteToken,
        BlackSlotToken = BlackToken,
        OpponentMode = OpponentMode.Computer,
        CurrentFen = ChessConstants.StartingFen,
        Turn = PlayerColor.White,
        Status = GameStatus.Active,
        CreatedUtc = DateTime.UtcNow,
        UpdatedUtc = DateTime.UtcNow,
    };

    /// <summary>
    /// Stubs the rules engine so that White's ply is legal and yields the given FEN.
    /// </summary>
    private void StubWhitePly(Game game, string from, string to, string resultingFen)
    {
        _rulesEngine.TryApplyMove(game.CurrentFen, PlayerColor.White, from, to, null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "e4",
                ResultingFen = resultingFen,
                IsCheck = false,
            });
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_WhitePly_ConsultsAiOnceAppliesReplySavesAndNotifiesOnce()
    {
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        const string afterBlackFen = "rnbqkbnr/pppp1ppp/8/4p3/4P3/8/PPPP1PPP/RNBQKBNR w KQkq e6 0 2";
        _rulesEngine.TryApplyMove(afterWhiteFen, PlayerColor.Black, "e7", "e5", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "e5",
                ResultingFen = afterBlackFen,
                IsCheck = false,
            });

        // The AI commits to e7-e5 for Black in the position the human's ply just produced.
        _chessAi.ChooseMove(afterWhiteFen, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // Exactly one consultation for the reply — never a search, never a retry.
        _chessAi.Received(1).ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _chessAi.Received(1).ChooseMove(afterWhiteFen, PlayerColor.Black);

        // Both plies landed, in order, through the shared ply path.
        Assert.Equal(2, updated.Moves.Count);
        Assert.Equal(1, updated.Moves[0].MoveNumber);
        Assert.Equal(PlayerColor.White, updated.Moves[0].PlyColor);
        Assert.Equal(2, updated.Moves[1].MoveNumber);
        Assert.Equal(PlayerColor.Black, updated.Moves[1].PlyColor);
        Assert.Equal("e5", updated.Moves[1].San);
        Assert.Equal(afterBlackFen, updated.CurrentFen);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        // Q-1 option 2: one save covers the human ply plus the AI reply, and exactly one
        // post-reply notification follows it.
        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiReplyEndingInCheckmate_SettlesOutcomeAndStillSavesOnce()
    {
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        const string matingFen = "rnb1kbnr/pppp1ppp/8/4p3/4P3/8/PPPP1PPP/RNBQKBNR w KQkq - 0 2";
        _rulesEngine.TryApplyMove(afterWhiteFen, PlayerColor.Black, "d8", "h4", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "Qh4#",
                ResultingFen = matingFen,
                IsCheck = true,
                IsCheckmate = true,
            });

        _chessAi.ChooseMove(afterWhiteFen, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "d8",
            ToSquare = "h4",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.Received(1).ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        // The reply's outcome is settled through the same ply path as any other move.
        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.BlackWins, updated.Result);
        Assert.Equal(GameResultReason.Checkmate, updated.ResultReason);
        Assert.True(updated.Moves[1].IsCheckmate);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiAnswersNull_KeepsHumanPlyAsLastWord()
    {
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        // The fail-empty answer: no qualifying move for the position. Not an error.
        _chessAi.ChooseMove(afterWhiteFen, PlayerColor.Black).Returns((ChosenMove?)null);

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.Received(1).ChooseMove(afterWhiteFen, PlayerColor.Black);

        // The human's ply stands alone; nothing further is applied to the board.
        Assert.Single(updated.Moves);
        Assert.Equal(afterWhiteFen, updated.CurrentFen);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_HumanModeGame_NeverConsultsAi()
    {
        // The OpponentMode discriminator alone marks this as a two-human game; every other signal
        // (Active, Black to move after the ply) would otherwise invite a reply.
        var game = NewComputerGame();
        game.OpponentMode = OpponentMode.Human;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_NullDiscriminator_LegacyRowNeverConsultsAi()
    {
        // Legacy rows that predate the OpponentMode column read back as null, which normalizes to
        // the Human behavior — so the AI must not answer even though the AI is wired in.
        var game = NewComputerGame();
        game.OpponentMode = null;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        Assert.Single(updated.Moves);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_HumanPlyEndsGame_NeverConsultsAi()
    {
        // The human's ply delivers checkmate, so the game is no longer Active at the reply
        // decision point: there is nothing left for the AI to answer.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string matingFen = "rnbqkbnr/pppp1ppp/5q2/4p3/4P1K1/8/PPPP1PPP/RNBQ1BNR b kq - 0 4";
        _rulesEngine.TryApplyMove(game.CurrentFen, PlayerColor.White, "g2", "g4", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "g4",
                ResultingFen = matingFen,
                IsCheck = true,
                IsCheckmate = true,
            });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "g2", "g4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.WhiteWins, updated.Result);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_TurnStillOnWhiteAfterPly_NeverConsultsAi()
    {
        // The turn guard, isolated from the others: a ply played with the BLACK seat's token
        // leaves the turn back on White, so no reply is owed to the AI — the reply belongs to
        // Black's turn alone, and the service decides purely on its own recorded Turn.
        var game = NewComputerGame();
        game.Turn = PlayerColor.Black;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterBlackFen = "rnbqkbnr/pppp1ppp/8/4p3/8/8/PPPPPPPP/RNBQKBNR w KQkq e6 0 2";
        _rulesEngine.TryApplyMove(game.CurrentFen, PlayerColor.Black, "e7", "e5", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "e5",
                ResultingFen = afterBlackFen,
                IsCheck = false,
            });

        // The AI is wired and would happily answer if asked, so this pins the guard itself.
        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e2",
            ToSquare = "e4",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, BlackToken, "e7", "e5", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_NoAiWired_NeverConsultsAiAndSavesOnce()
    {
        // The service is constructed without an IChessAi — the fail-safe configuration that must
        // fall back to plain human-move behavior.
        var sutWithoutAi = new GameService(_repository, _rulesEngine, _notifier);

        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubWhitePly(game, "e2", "e4", afterWhiteFen);

        var updated = await sutWithoutAi.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiChosenPromotion_CarriesPromotionPieceIntoPlyPath()
    {
        var game = NewComputerGame();
        game.CurrentFen = "8/P7/8/8/8/8/7k/K7 w - - 0 1";
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterWhiteFen = "Q7/8/8/8/8/8/7k/K7 b - - 0 1";
        _rulesEngine.TryApplyMove(game.CurrentFen, PlayerColor.White, "a7", "a8", PromotionPieceType.Queen).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "a8=Q",
                ResultingFen = afterWhiteFen,
                IsCheck = false,
            });

        const string afterBlackFen = "Q7/8/8/8/8/8/6k1/K7 w - - 1 2";
        _rulesEngine.TryApplyMove(afterWhiteFen, PlayerColor.Black, "h2", "g1", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "Kg1",
                ResultingFen = afterBlackFen,
                IsCheck = false,
            });

        _chessAi.ChooseMove(afterWhiteFen, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "h2",
            ToSquare = "g1",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "a7", "a8", PromotionPieceType.Queen);

        _chessAi.Received(1).ChooseMove(afterWhiteFen, PlayerColor.Black);

        // The chosen move is handed straight back to the rules engine exactly as the AI chose it,
        // including the promotion field (null here) rather than a hard-coded assumption.
        _ = _rulesEngine.Received(1).TryApplyMove(afterWhiteFen, PlayerColor.Black, "h2", "g1", null);
        Assert.Equal(2, updated.Moves.Count);
        Assert.Equal(afterBlackFen, updated.CurrentFen);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
    }
}
