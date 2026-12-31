using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Exceptions;
using ChessMvp.Domain.Services;
using NSubstitute;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// The remaining coverage of the synchronous computer-reply flow inside
/// <see cref="GameService.SubmitMoveAsync"/>: promotion plies chosen by the <see cref="IChessAi"/>
/// for its own reply, and the zero-notification side of the flow.
/// <para>
/// The promotion coverage pins that a chosen promotion move is applied through the same ply path
/// as any other move — the promotion piece the AI committed to is the one handed to
/// <see cref="IChessRulesEngine.TryApplyMove"/> and the one recorded on the reply's
/// <see cref="Move"/> entity — while the exchange still costs exactly one save and one
/// notification.
/// </para>
/// <para>
/// The zero-notification coverage pins both halves of the contract. A submission that fails
/// before its ply is applied (not active, out of turn, unknown seat token, illegal ply, missing
/// promotion piece) emits NO notification at all — and saves nothing and consults nobody. A
/// submission that succeeds but whose AI reply does not fire, because one of the reply guards
/// failed, emits exactly the human ply's own single notification — never a second, post-reply
/// one.
/// </para>
/// <para>
/// The "no post-reply notification" claim is pinned mechanically rather than by call count alone:
/// every notification is observed at the moment it fires, and the number of plies the game
/// carried at that moment distinguishes the reply flow's single notification (two plies — the
/// completed exchange) from the human-move flow's single notification (one ply — the human ply
/// alone, with nothing following it).
/// </para>
/// </summary>
public class GameServiceComputerGameReplyFlowPromotionAndNotificationTests
{
    private static readonly Guid WhiteToken = Guid.NewGuid();
    private static readonly Guid BlackToken = Guid.NewGuid();

    private readonly IGameRepository _repository = Substitute.For<IGameRepository>();
    private readonly IChessRulesEngine _rulesEngine = Substitute.For<IChessRulesEngine>();
    private readonly IGameNotifier _notifier = Substitute.For<IGameNotifier>();
    private readonly IChessAi _chessAi = Substitute.For<IChessAi>();
    private readonly GameService _sut;

    /// <summary>
    /// How many plies the game carried at the moment of EACH notification, in notification order.
    /// </summary>
    private readonly List<int> _pliesAtEachNotification = new();

    public GameServiceComputerGameReplyFlowPromotionAndNotificationTests()
    {
        _sut = new GameService(_repository, _rulesEngine, _notifier, _chessAi);

        _notifier
            .When(x => x.NotifyGameUpdatedAsync(Arg.Any<Game>()))
            .Do(call => _pliesAtEachNotification.Add(((Game)call[0]).Moves.Count));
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
    /// Stubs the rules engine so that the ply described is legal and yields the given follow-up
    /// position. The promotion argument is part of the match, so a stub pinned to
    /// <c>PromotionPieceType.Queen</c> will only satisfy a caller that actually passes the queen.
    /// </summary>
    private void StubLegalPly(
        string fromFen,
        PlayerColor color,
        string from,
        string to,
        PromotionPieceType? promotion,
        string san,
        string resultingFen,
        bool isCheck = false,
        bool isCheckmate = false)
    {
        _rulesEngine.TryApplyMove(fromFen, color, from, to, promotion).Returns(new MoveApplicationResult
        {
            IsLegal = true,
            San = san,
            ResultingFen = resultingFen,
            IsCheck = isCheck,
            IsCheckmate = isCheckmate,
        });
    }

    /// <summary>
    /// Asserts the exact notification set of a submission whose AI reply did not fire: ONE
    /// notification — the human ply's own — with no post-reply notification behind it, proven by
    /// the game holding only the human ply at the moment that single notification fired.
    /// </summary>
    private void AssertOnlyHumanPlyNotificationEmitted()
    {
        Assert.Single(_pliesAtEachNotification);
        Assert.Equal(1, _pliesAtEachNotification[0]);
    }

    /// <summary>
    /// Asserts the total absence of side effects a submission that never completed must leave
    /// behind: no ply ever reached the rules engine, the AI was never consulted, nothing was
    /// persisted, and no notification — not even the human ply's own — was emitted.
    /// </summary>
    private void AssertNothingHappenedAtAll()
    {
        _ = _rulesEngine.DidNotReceive().TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _ = _repository.DidNotReceive().SaveChangesAsync();
        _ = _notifier.DidNotReceive().NotifyGameUpdatedAsync(Arg.Any<Game>());
        Assert.Empty(_pliesAtEachNotification);
    }

    // ---------------------------------------------------------------------------------------------
    // Promotion in the AI reply flow
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiReplyPromotesToQueen_AppliesThroughPlyPathAndSavesOnce()
    {
        // White's king starts far from the promotion square, so Black can crown on e1 without the
        // position involving check: the promotion itself is the only thing under test.
        var game = NewComputerGame();
        game.CurrentFen = "4k3/8/8/8/8/8/4p3/7K w - - 0 1";
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "4k3/8/8/8/8/8/4p2K/8 b - - 1 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "h1", "h2", null, "Kh2", afterHumanPly);

        const string afterPromotion = "4k3/8/8/8/8/8/7K/4q3 w - - 0 2";
        StubLegalPly(afterHumanPly, PlayerColor.Black, "e2", "e1", PromotionPieceType.Queen, "e1=Q", afterPromotion);

        // The AI commits to promoting the e2 pawn, carrying the promotion piece in its answer.
        _chessAi.ChooseMove(afterHumanPly, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "e2",
            ToSquare = "e1",
            Promotion = PromotionPieceType.Queen,
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "h1", "h2", null);

        _chessAi.Received(1).ChooseMove(afterHumanPly, PlayerColor.Black);

        // The chosen promotion is applied through the same ply path as any other move: the
        // promotion piece the AI committed to is exactly the one handed to the rules engine —
        // this stub only matches a caller that passes the queen.
        _ = _rulesEngine.Received(1).TryApplyMove(
            afterHumanPly, PlayerColor.Black, "e2", "e1", PromotionPieceType.Queen);

        // ... and exactly the one recorded on the reply's move entity.
        Assert.Equal(2, updated.Moves.Count);
        Assert.Equal(2, updated.Moves[1].MoveNumber);
        Assert.Equal(PlayerColor.Black, updated.Moves[1].PlyColor);
        Assert.Equal("e2", updated.Moves[1].FromSquare);
        Assert.Equal("e1", updated.Moves[1].ToSquare);
        Assert.Equal(PromotionPieceType.Queen, updated.Moves[1].PromotionPiece);
        Assert.Equal("e1=Q", updated.Moves[1].San);
        Assert.Equal(afterPromotion, updated.Moves[1].ResultingFen);

        Assert.Equal(afterPromotion, updated.CurrentFen);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        // One save and one notification cover the human ply plus the promoted reply together.
        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        Assert.Single(_pliesAtEachNotification);
        Assert.Equal(2, _pliesAtEachNotification[0]);
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiReplyUnderpromotesToKnight_PromotionPieceTravelsVerbatim()
    {
        // The underpromotion twin: if the reply path ever defaulted or hard-coded a promotion
        // piece (queen being the obvious candidate), this is the test that catches it.
        var game = NewComputerGame();
        game.CurrentFen = "4k3/8/8/8/8/8/4p3/7K w - - 0 1";
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "4k3/8/8/8/8/8/4p2K/8 b - - 1 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "h1", "h2", null, "Kh2", afterHumanPly);

        const string afterUnderpromotion = "4k3/8/8/8/8/8/7K/4n3 w - - 0 2";
        StubLegalPly(afterHumanPly, PlayerColor.Black, "e2", "e1", PromotionPieceType.Knight, "e1=N", afterUnderpromotion);

        _chessAi.ChooseMove(afterHumanPly, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "e2",
            ToSquare = "e1",
            Promotion = PromotionPieceType.Knight,
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "h1", "h2", null);

        _chessAi.Received(1).ChooseMove(afterHumanPly, PlayerColor.Black);

        // The knight — not a default queen — is what reaches the rules engine...
        _ = _rulesEngine.Received(1).TryApplyMove(
            afterHumanPly, PlayerColor.Black, "e2", "e1", PromotionPieceType.Knight);
        _ = _rulesEngine.DidNotReceive().TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), PromotionPieceType.Queen);

        // ... and what is persisted on the reply's move record.
        Assert.Equal(2, updated.Moves.Count);
        Assert.Equal(PromotionPieceType.Knight, updated.Moves[1].PromotionPiece);
        Assert.Equal("e1=N", updated.Moves[1].San);
        Assert.Equal(afterUnderpromotion, updated.CurrentFen);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        Assert.Single(_pliesAtEachNotification);
        Assert.Equal(2, _pliesAtEachNotification[0]);
    }

    // ---------------------------------------------------------------------------------------------
    // Zero-notification: guard failure in the reply path — the human ply's notification only
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SubmitMoveAsync_HumanModeGame_ReplyGuardFails_EmitsOnlyTheHumanPlyNotification()
    {
        // The OpponentMode discriminator alone marks this as a two-human game; every other signal
        // (Active, Black to move after the ply, an AI that is wired in and willing) would
        // otherwise invite a reply.
        var game = NewComputerGame();
        game.OpponentMode = OpponentMode.Human;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "e2", "e4", null, "e4", afterHumanPly);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        // Exactly one ply — the human's — ever reached the rules engine, so no reply ply exists.
        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        Assert.Single(updated.Moves);
        Assert.Equal(afterHumanPly, updated.CurrentFen);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        AssertOnlyHumanPlyNotificationEmitted();
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_HumanPlyMates_ReplyGuardFails_EmitsOnlyTheHumanPlyNotification()
    {
        // The human's back-rank mate ends the game, so the game is no longer Active at the reply
        // decision point: there is nothing left for the AI to answer.
        var game = NewComputerGame();
        game.CurrentFen = "6k1/5ppp/8/8/8/8/8/R6K w - - 0 1";
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string matingFen = "R5k1/5ppp/8/8/8/8/8/7K b - - 1 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "a1", "a8", null, "Ra8#", matingFen, isCheck: true, isCheckmate: true);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "f7",
            ToSquare = "f6",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "a1", "a8", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(matingFen, updated.CurrentFen);
        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.WhiteWins, updated.Result);
        Assert.Equal(GameResultReason.Checkmate, updated.ResultReason);
        Assert.True(updated.Moves[0].IsCheckmate);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        AssertOnlyHumanPlyNotificationEmitted();
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_TurnStaysWithTheHuman_ReplyGuardFails_EmitsOnlyTheHumanPlyNotification()
    {
        // The turn guard, isolated from the others: a ply played with the BLACK seat's token
        // leaves the turn back on White, so no reply is owed — the reply belongs to Black's turn
        // alone, and the service decides purely on its own recorded Turn.
        var game = NewComputerGame();
        game.Turn = PlayerColor.Black;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "rnbqkbnr/pppp1ppp/8/4p3/8/8/PPPPPPPP/RNBQKBNR w KQkq e6 0 2";
        StubLegalPly(game.CurrentFen, PlayerColor.Black, "e7", "e5", null, "e5", afterHumanPly);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e2",
            ToSquare = "e4",
        });

        var updated = await _sut.SubmitMoveAsync(game.Id, BlackToken, "e7", "e5", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        Assert.Single(updated.Moves);
        Assert.Equal(afterHumanPly, updated.CurrentFen);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        AssertOnlyHumanPlyNotificationEmitted();
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_NoAiWired_ReplyGuardFails_EmitsOnlyTheHumanPlyNotification()
    {
        // The service is constructed without an IChessAi — the fail-safe configuration that must
        // fall back to plain human-move behavior.
        var sutWithoutAi = new GameService(_repository, _rulesEngine, _notifier);

        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "e2", "e4", null, "e4", afterHumanPly);

        var updated = await sutWithoutAi.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(afterHumanPly, updated.CurrentFen);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        AssertOnlyHumanPlyNotificationEmitted();
    }

    [Fact]
    public async Task SubmitMoveAsync_ComputerGame_AiHasNoMove_EmitsOnlyTheHumanPlyNotification()
    {
        // The guards all pass and the AI IS consulted — it simply has no qualifying move. The
        // human's ply is the last word, so there is no reply ply and no post-reply notification.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterHumanPly = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
        StubLegalPly(game.CurrentFen, PlayerColor.White, "e2", "e4", null, "e4", afterHumanPly);

        _chessAi.ChooseMove(afterHumanPly, PlayerColor.Black).Returns((ChosenMove?)null);

        var updated = await _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.Received(1).ChooseMove(afterHumanPly, PlayerColor.Black);

        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        Assert.Single(updated.Moves);
        Assert.Equal(afterHumanPly, updated.CurrentFen);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await _repository.Received(1).SaveChangesAsync();
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        AssertOnlyHumanPlyNotificationEmitted();
    }

    // ---------------------------------------------------------------------------------------------
    // Zero-notification: the submission itself fails — nothing at all is emitted
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SubmitMoveAsync_GameNotActive_NothingSavedOrNotifiedAtAll()
    {
        var game = NewComputerGame();
        game.Status = GameStatus.Ended;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var exception = await Assert.ThrowsAsync<GameNotActiveException>(
            () => _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null));

        Assert.Contains("not currently active", exception.Message);
        Assert.Equal(GameStatus.Ended, game.Status);
        AssertNothingHappenedAtAll();
    }

    [Fact]
    public async Task SubmitMoveAsync_OutOfTurnPly_NothingSavedOrNotifiedAtAll()
    {
        // White is to move; the Black seat's ply is rejected before anything is applied.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        await Assert.ThrowsAsync<NotYourTurnException>(
            () => _sut.SubmitMoveAsync(game.Id, BlackToken, "e7", "e5", null));

        Assert.Empty(game.Moves);
        AssertNothingHappenedAtAll();
    }

    [Fact]
    public async Task SubmitMoveAsync_UnknownSlotToken_NothingSavedOrNotifiedAtAll()
    {
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        await Assert.ThrowsAsync<InvalidSlotTokenException>(
            () => _sut.SubmitMoveAsync(game.Id, Guid.NewGuid(), "e2", "e4", null));

        Assert.Empty(game.Moves);
        AssertNothingHappenedAtAll();
    }

    [Fact]
    public async Task SubmitMoveAsync_IllegalHumanPly_NothingSavedOrNotifiedAtAll()
    {
        // The rules engine rejects the human's ply, so the exchange dies before a reply could
        // ever be owed to the AI.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        _rulesEngine.TryApplyMove(game.CurrentFen, PlayerColor.White, "e2", "e5", null).Returns(
            MoveApplicationResult.Illegal(MoveFailureReason.IllegalMove));

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var exception = await Assert.ThrowsAsync<IllegalMoveException>(
            () => _sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e5", null));

        Assert.Contains("not legal", exception.Message);

        // The single rules-engine consultation is the rejected human ply itself...
        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        // ... and nothing else happened: no AI consultation, no save, no notification at all.
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _ = _repository.DidNotReceive().SaveChangesAsync();
        _ = _notifier.DidNotReceive().NotifyGameUpdatedAsync(Arg.Any<Game>());
        Assert.Empty(_pliesAtEachNotification);
        Assert.Empty(game.Moves);
    }

    [Fact]
    public async Task SubmitMoveAsync_PromotionPieceOmitted_NothingSavedOrNotifiedAtAll()
    {
        // The human's ply IS a promotion but arrives without a piece: rejected up front, so no
        // ply is applied and the AI is never even consulted about the position.
        var game = NewComputerGame();
        game.CurrentFen = "8/P7/8/8/8/8/7k/K7 w - - 0 1";
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        _rulesEngine.IsPromotionMove(game.CurrentFen, "a7", "a8").Returns(true);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "h2",
            ToSquare = "g1",
        });

        await Assert.ThrowsAsync<PromotionRequiredException>(
            () => _sut.SubmitMoveAsync(game.Id, WhiteToken, "a7", "a8", null));

        Assert.Equal("8/P7/8/8/8/8/7k/K7 w - - 0 1", game.CurrentFen);
        AssertNothingHappenedAtAll();
    }
}
