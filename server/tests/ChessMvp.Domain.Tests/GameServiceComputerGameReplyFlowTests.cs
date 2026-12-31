using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Exceptions;
using ChessMvp.Domain.Services;
using NSubstitute;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// Scenarios A&ndash;E for the synchronous, in-service computer reply that
/// <see cref="GameService.SubmitMoveAsync"/> plays immediately after the human's ply.
/// <para>
/// The reply is gated on four guards, evaluated in order, and the reply fires only when ALL of
/// them hold in the position the human's ply just produced:
/// </para>
/// <list type="table">
/// <item><term>A</term><description>every guard passes &mdash; the reply fires: the AI is
/// consulted exactly once, its choice is applied, and BOTH plies land on a single
/// <see cref="IGameRepository.SaveChangesAsync"/> followed by a single
/// notification.</description></item>
/// <item><term>B</term><description>the <see cref="Entities.OpponentMode"/> guard fails (a
/// Human game, or a legacy row whose discriminator reads back null) &mdash; zero AI
/// consultations.</description></item>
/// <item><term>C</term><description>the game-status guard fails (the human's ply ended the
/// game) &mdash; zero AI consultations.</description></item>
/// <item><term>D</term><description>the turn-color guard fails (it is not Black to move after
/// the ply) &mdash; zero AI consultations.</description></item>
/// <item><term>E</term><description>the AI-wiring guard fails (no <see cref="IChessAi"/> was
/// constructed into the service) &mdash; the reply cannot fire at all.</description></item>
/// </list>
/// <para>
/// Scenarios B&ndash;E each isolate ONE guard by leaving every other guard in the passing state,
/// so a passing test proves that the isolated guard alone suppressed the reply. In every
/// scenario the human's own ply is still persisted by exactly one save and followed by exactly
/// one notification &mdash; a guard failure must never add a second save or a second
/// notification, only skip the reply.
/// </para>
/// <para>
/// All collaborators (<see cref="IChessAi"/>, <see cref="IGameRepository"/>,
/// <see cref="IChessRulesEngine"/>, <see cref="IGameNotifier"/>) are mocks or hand-rolled fakes,
/// so no database, rules implementation, or transport is ever touched.
/// </para>
/// </summary>
public class GameServiceComputerGameReplyFlowTests
{
    private static readonly Guid WhiteToken = Guid.NewGuid();
    private static readonly Guid BlackToken = Guid.NewGuid();

    private readonly IGameRepository _repository = Substitute.For<IGameRepository>();
    private readonly IChessRulesEngine _rulesEngine = Substitute.For<IChessRulesEngine>();
    private readonly IGameNotifier _notifier = Substitute.For<IGameNotifier>();
    private readonly IChessAi _chessAi = Substitute.For<IChessAi>();

    /// <summary>The position after the human's 1.e4 — Black to move, exactly what the AI must see.</summary>
    private const string AfterWhiteE4 = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";

    /// <summary>The position after the AI's 1...e5 reply — White to move again.</summary>
    private const string AfterBlackE5 = "rnbqkbnr/pppp1ppp/8/4p3/4P3/8/PPPP1PPP/RNBQKBNR w KQkq e6 0 2";

    /// <summary>
    /// An Active Computer-mode game at the point where the human (White) is to move — the
    /// baseline fixture on which every scenario's guard matrix is built.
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

    /// <summary>Stubs the rules engine so the human's 1.e4 is legal and yields the given FEN.</summary>
    private void StubWhitePlaysE4(Game game)
    {
        _rulesEngine
            .TryApplyMove(ChessConstants.StartingFen, PlayerColor.White, "e2", "e4", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "e4",
                ResultingFen = AfterWhiteE4,
                IsCheck = false,
            });
    }

    /// <summary>Stubs the rules engine so the AI's 1...e5 reply is legal and yields the given FEN.</summary>
    private void StubBlackRepliesE5()
    {
        _rulesEngine
            .TryApplyMove(AfterWhiteE4, PlayerColor.Black, "e7", "e5", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "e5",
                ResultingFen = AfterBlackE5,
                IsCheck = false,
            });
    }

    /// <summary>The shared tail every scenario must end on: one save, one notification — no more.</summary>
    private async Task AssertSingleSaveAndSingleNotification(Game game)
    {
        await _repository.Received(1).SaveChangesAsync();
        await _repository.DidNotReceive().AddAsync(Arg.Any<Game>());
        await _notifier.Received(1).NotifyGameUpdatedAsync(game);
        await _notifier.Received(1).NotifyGameUpdatedAsync(Arg.Any<Game>());
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario A — every guard passes, so the reply fires.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScenarioA_AllGuardsPass_ReplyFires_WithExactlyOneAiConsultation_SingleSave_SingleNotification()
    {
        // Computer mode + still Active + Black to move after the ply + an AI wired in: the full
        // guard matrix passes, so the reply is owed and must fire.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);
        StubBlackRepliesE5();

        // A hand-rolled counting fake rather than the substitute: it records every consultation
        // it is handed, so the "exactly once" claim is measured by the seam itself.
        var ai = new CountingChessAi(new ChosenMove { FromSquare = "e7", ToSquare = "e5" });
        var sut = new GameService(_repository, _rulesEngine, _notifier, ai);

        var updated = await sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // Exactly one IChessAi consultation — never a search, never a retry.
        Assert.Equal(1, ai.Consultations);
        var seen = Assert.Single(ai.SeenPositions);
        Assert.Equal(AfterWhiteE4, seen.Fen);
        Assert.Equal(PlayerColor.Black, seen.Side);

        // Both plies landed through the shared ply path: the human's, then the AI's.
        Assert.Equal(2, updated.Moves.Count);
        Assert.Equal(PlayerColor.White, updated.Moves[0].PlyColor);
        Assert.Equal(PlayerColor.Black, updated.Moves[1].PlyColor);
        Assert.Equal("e5", updated.Moves[1].San);
        Assert.Equal(AfterBlackE5, updated.CurrentFen);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        // One save makes the human ply plus the reply durable, and exactly one post-reply
        // notification follows it.
        await AssertSingleSaveAndSingleNotification(game);
    }

    [Fact]
    public async Task ScenarioA_AllGuardsPass_AiAnswersNull_StillExactlyOneConsultation_AndHumanPlyStandsAlone()
    {
        // The guards all pass, so the seam IS consulted exactly once — but its fail-empty answer
        // (null) is not an error: the human's ply stays the last word and nothing else is applied.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);

        var ai = new CountingChessAi(answer: null);
        var sut = new GameService(_repository, _rulesEngine, _notifier, ai);

        var updated = await sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        Assert.Equal(1, ai.Consultations);
        Assert.Equal(AfterWhiteE4, ai.SeenPositions.Single().Fen);

        // No reply ply was ever attempted: only the human's ply went through the rules engine.
        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(AfterWhiteE4, updated.CurrentFen);
        Assert.Equal(GameStatus.Active, updated.Status);
        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        await AssertSingleSaveAndSingleNotification(game);
    }

    [Fact]
    public async Task ScenarioA_AllGuardsPass_ReplyEndingTheGame_StillExactlyOneConsultation_SingleSave_SingleNotification()
    {
        // The reply can itself be the game-ending ply; that changes the settled outcome, never
        // the consultation count, the save count, or the notification count.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);

        const string matingFen = "rnb1kbnr/pppp1ppp/8/4p3/4P3/8/PPPP1PPP/RNBQKBNR w KQkq - 0 2";
        _rulesEngine
            .TryApplyMove(AfterWhiteE4, PlayerColor.Black, "d8", "h4", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "Qh4#",
                ResultingFen = matingFen,
                IsCheck = true,
                IsCheckmate = true,
            });

        _chessAi.ChooseMove(AfterWhiteE4, PlayerColor.Black).Returns(new ChosenMove
        {
            FromSquare = "d8",
            ToSquare = "h4",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // Exactly one consultation, for Black, on the position the human's ply produced.
        _chessAi.Received(1).ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _chessAi.Received(1).ChooseMove(AfterWhiteE4, PlayerColor.Black);
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), PlayerColor.White);

        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.BlackWins, updated.Result);
        Assert.Equal(GameResultReason.Checkmate, updated.ResultReason);
        Assert.Equal(2, updated.Moves.Count);

        await AssertSingleSaveAndSingleNotification(game);
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario B — the OpponentMode guard fails: not the AI's game.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScenarioB_HumanModeGame_ZeroAiConsultations_HumanPlyStillSavesAndNotifiesOnce()
    {
        // Only the OpponentMode discriminator differs from the Scenario A fixture: the game is a
        // two-human game, so Black's seat is a person's, not the AI's. Every other guard (Active,
        // Black to move after the ply, AI wired) is in the passing state.
        var game = NewComputerGame();
        game.OpponentMode = OpponentMode.Human;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);

        // The AI is wired and would happily answer if asked, which pins the guard itself.
        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // Zero consultations — the AI is never asked on a game it does not own.
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _chessAi.Received(0).ChooseMove(Arg.Any<string>(), PlayerColor.Black);

        // No reply ply was attempted; the human's ply stands alone.
        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(AfterWhiteE4, updated.CurrentFen);
        Assert.Equal(GameStatus.Active, updated.Status);

        // The guard failure skips only the reply: the human's own single save and single
        // notification still happen, and no second one is added.
        await AssertSingleSaveAndSingleNotification(game);
    }

    [Fact]
    public async Task ScenarioB_LegacyNullDiscriminator_ZeroAiConsultations()
    {
        // Rows written before the OpponentMode column existed read back as null, which normalizes
        // to the Human behavior — so the AI must not answer even though it is wired in and every
        // other guard passes.
        var game = NewComputerGame();
        game.OpponentMode = null;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);

        await AssertSingleSaveAndSingleNotification(game);
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario C — the game-status guard fails: the human's ply already ended the game.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScenarioC_HumanPlyDeliversCheckmate_ZeroAiConsultations_TheGameHasNothingLeftToAnswer()
    {
        // Computer mode, AI wired, and the ply leaves the turn on Black — only the status guard
        // fails, because the human's ply delivered checkmate and the game is no longer Active at
        // the reply decision point.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string matingFen = "rnbqkbnr/pppp1ppp/5q2/4p3/4P1K1/8/PPPP1PPP/RNBQ1BNR b kq - 0 4";
        _rulesEngine
            .TryApplyMove(ChessConstants.StartingFen, PlayerColor.White, "g2", "g4", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "g4",
                ResultingFen = matingFen,
                IsCheck = true,
                IsCheckmate = true,
            });

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, WhiteToken, "g2", "g4", null);

        // Zero consultations: a decided game is never handed to the AI.
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.WhiteWins, updated.Result);
        Assert.Equal(GameResultReason.Checkmate, updated.ResultReason);

        // The game-ending human ply is still saved and notified exactly once.
        await AssertSingleSaveAndSingleNotification(game);
    }

    [Fact]
    public async Task ScenarioC_HumanPlyDeliversStalemate_ZeroAiConsultations()
    {
        // The complementary terminal outcome: a stalemating human ply ends the game just as
        // decisively, so the status guard suppresses the reply identically.
        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string stalemateFen = "7k/5Q2/6K1/8/8/8/8/8 b - - 79 120";
        _rulesEngine
            .TryApplyMove(ChessConstants.StartingFen, PlayerColor.White, "f7", "f8", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "Qf8",
                ResultingFen = stalemateFen,
                IsCheck = false,
                IsStalemate = true,
            });

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e7",
            ToSquare = "e5",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, WhiteToken, "f7", "f8", null);

        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());

        Assert.Single(updated.Moves);
        Assert.Equal(GameStatus.Ended, updated.Status);
        Assert.Equal(GameResult.Draw, updated.Result);
        Assert.Equal(GameResultReason.Stalemate, updated.ResultReason);

        await AssertSingleSaveAndSingleNotification(game);
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario D — the turn-color guard fails: the reply is not owed to Black.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScenarioD_TurnStillOnWhiteAfterPly_ZeroAiConsultations_TheReplyBelongsToBlacksTurnAlone()
    {
        // Computer mode, Active, AI wired — but the submitted ply was played with the BLACK
        // seat's token, so the turn lands back on White. The reply is genuinely owed only on
        // Black's turn, and the service decides purely on its own recorded Turn.
        var game = NewComputerGame();
        game.Turn = PlayerColor.Black;
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        const string afterBlackE5 = "rnbqkbnr/pppp1ppp/8/4p3/8/8/PPPPPPPP/RNBQKBNR w KQkq e6 0 1";
        _rulesEngine
            .TryApplyMove(ChessConstants.StartingFen, PlayerColor.Black, "e7", "e5", null)
            .Returns(new MoveApplicationResult
            {
                IsLegal = true,
                San = "e5",
                ResultingFen = afterBlackE5,
                IsCheck = false,
            });

        _chessAi.ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>()).Returns(new ChosenMove
        {
            FromSquare = "e2",
            ToSquare = "e4",
        });

        var updated = await _sutWithAi().SubmitMoveAsync(game.Id, BlackToken, "e7", "e5", null);

        // Zero consultations: the AI is never asked to move on a turn that is not its own color.
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), PlayerColor.White);
        _chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), PlayerColor.Black);

        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.White, updated.Turn);
        Assert.Equal(GameStatus.Active, updated.Status);

        await AssertSingleSaveAndSingleNotification(game);
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario E — the AI-wiring guard fails: no IChessAi was constructed into the service.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ScenarioE_NoAiWired_ReplyCannotFire_HumanPlyStillSavesAndNotifiesOnce()
    {
        // The fail-safe configuration: the service is constructed with every collaborator EXCEPT
        // an IChessAi, so even a Computer-mode, Active, Black-to-move game cannot produce a
        // reply. The pure human-vs-human behavior must be preserved.
        var sutWithoutAi = new GameService(_repository, _rulesEngine, _notifier);

        var game = NewComputerGame();
        _repository.GetByIdWithMovesAsync(game.Id).Returns(game);
        StubWhitePlaysE4(game);

        var updated = await sutWithoutAi.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // With no seam wired there is nothing to count consultations on, so the zero-consultation
        // claim is pinned by its observable consequence: exactly ONE ply was ever resolved by the
        // rules engine. A fired reply would necessarily have driven a second TryApplyMove call.
        _ = _rulesEngine.Received(1).TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());
        _ = _rulesEngine.Received(1).TryApplyMove(
            ChessConstants.StartingFen, PlayerColor.White, "e2", "e4", null);
        _ = _rulesEngine.DidNotReceive().TryApplyMove(
            Arg.Any<string>(), PlayerColor.Black, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        // The human's ply stands alone; nothing was answered onto the board.
        Assert.Single(updated.Moves);
        Assert.Equal(PlayerColor.Black, updated.Turn);
        Assert.Equal(AfterWhiteE4, updated.CurrentFen);
        Assert.Equal(GameStatus.Active, updated.Status);

        // Degraded to the human-only path, but never degraded below it: still one save and one
        // notification for the ply that was played.
        await AssertSingleSaveAndSingleNotification(game);
    }

    /// <summary>
    /// The system under test with every collaborator wired, including the mocked AI — the
    /// configuration in which the reply is allowed to fire.
    /// </summary>
    private GameService _sutWithAi() => new(_repository, _rulesEngine, _notifier, _chessAi);

    /// <summary>
    /// A hand-rolled fake for the <see cref="IChessAi"/> seam. It answers a fixed move (or the
    /// fail-empty <see langword="null"/>) and records every consultation it is handed, so tests
    /// can measure the consultation count at the seam itself rather than only through a
    /// substitute's call log.
    /// </summary>
    private sealed class CountingChessAi : IChessAi
    {
        private readonly ChosenMove? _answer;

        public CountingChessAi(ChosenMove? answer) => _answer = answer;

        /// <summary>How many times the service consulted the seam.</summary>
        public int Consultations { get; private set; }

        /// <summary>Every (FEN, side-to-move) pair the seam was asked about, in order.</summary>
        public IReadOnlyList<(string Fen, PlayerColor Side)> SeenPositions => _seenPositions;

        private readonly List<(string Fen, PlayerColor Side)> _seenPositions = new();

        public ChosenMove? ChooseMove(string fen, PlayerColor sideToMove)
        {
            Consultations++;
            _seenPositions.Add((fen, sideToMove));
            return _answer;
        }
    }
}
