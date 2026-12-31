using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// Human-mode isolation: the three ways a game can say "two humans" — an explicitly written
/// <see cref="OpponentMode.Human"/>, a discriminator that was simply never assigned (the
/// defaulted <c>CreateGameAsync()</c> call, leaving the entity's own initializer default in
/// place), and a legacy pre-column row that reads back <see langword="null"/> — must be
/// indistinguishable to <see cref="GameService"/>. Whatever the representation, the observable
/// Human-mode behavior has to come out byte-identical: the same persisted shape at creation, the
/// same join flow, and the same single-ply move submission with the computer-reply machinery
/// completely inert.
/// <para>
/// The same must hold for BOTH composition shapes: the service resolved out of a real DI
/// container with an <see cref="IChessAi"/> registered, and resolved out of the same container
/// with no AI registered at all. Wiring the AI must not change Human-mode behavior by a single
/// byte — the OpponentMode discriminator alone decides whether a reply is owed, so an AI that is
/// present but not owed a reply is never even consulted.
/// </para>
/// <para>
/// Each fact runs every representation through an identical scenario and compares a behavioral
/// fingerprint — a deterministic rendering of every observable field of the resulting game —
/// both across the representations and against a literal expected value, so "all legs equal" can
/// never pass merely because every leg drifted the same way. The only fields kept out of the
/// fingerprint are the per-run-random ones (minted slot tokens, timestamps); those are asserted
/// structurally instead (seat occupied/empty), which is the strongest identity claim available
/// for state the service mints fresh on every call.
/// </para>
/// </summary>
/// <remarks>
/// Scope boundary: this unit is exactly the six isolation facts below. The regression tail — the
/// full-suite run and the live bring-up/database verification that follows it — is dispatched as
/// a separate procedure gate (task-12) and is deliberately NOT executed ad hoc inside this unit.
/// </remarks>
public class GameServiceHumanModeIsolationTests
{
    private static readonly Guid WhiteToken = Guid.NewGuid();
    private static readonly Guid BlackToken = Guid.NewGuid();

    private const string AfterWhitePlyFen = "rnbqkbnr/pppppppp/8/4P3/8/8/PPPP1PPP/RNBQKBNR b KQkq e3 0 1";
    private const string AfterBlackPlyFen = "rnbqkbnr/pppp1ppp/8/4p3/4P3/8/PPPP1PPP/RNBQKBNR w KQkq e6 0 2";

    /// <summary>
    /// The three storage representations of "this is a two-human game" that must be isolated
    /// from one another — i.e. must not be distinguishable through behavior.
    /// </summary>
    private enum HumanRepresentation
    {
        /// <summary>The discriminator was written explicitly as <see cref="OpponentMode.Human"/>.</summary>
        ExplicitHuman,

        /// <summary>
        /// The discriminator was never assigned: the game came from a <c>CreateGameAsync()</c>
        /// call with the argument omitted, so the entity's own initializer default is what a
        /// read-back would hand the service.
        /// </summary>
        OmittedDefault,

        /// <summary>
        /// A legacy row written before the column existed, so the discriminator reads back
        /// <see langword="null"/> and must normalize to Human rather than surfacing a third
        /// "unknown" mode.
        /// </summary>
        LegacyNull,
    }

    /// <summary>What a creation call passes for the mode: the explicit value, or nothing.</summary>
    private enum CreationCall
    {
        ExplicitHuman,
        OmittedArgument,
    }

    /// <summary>
    /// The observable result of one scenario leg: the mutated game, the fingerprint of its
    /// Human-relevant behavior, and the discriminator exactly as stored on the row.
    /// </summary>
    private sealed record HumanOutcome(Game Game, string BehaviorFingerprint, string StoredMode);

    // ---------------------------------------------------------------------------------------------
    // Facts 1-3: an IChessAi IS wired into the DI container the service is resolved from.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Creation, with an AI wired: <c>CreateGameAsync(OpponentMode.Human)</c> and the defaulted
    /// <c>CreateGameAsync()</c> produce byte-identical games. The Human path is the fall-through
    /// of the Computer guard, so both calls must persist the same shape — Black seat empty,
    /// <see cref="GameStatus.WaitingForPlayer2"/> — and both must persist the discriminator as
    /// Human, which is also what makes a freshly created Human game distinguishable from (and
    /// behaviorally identical to) a legacy NULL row after normalization.
    /// </summary>
    [Fact]
    public async Task CreateGameAsync_WithAiWired_ExplicitHumanAndOmittedAreByteIdentical()
    {
        var explicitHuman = await RunCreationLegAsync(CreationCall.ExplicitHuman, withAi: true);
        var omitted = await RunCreationLegAsync(CreationCall.OmittedArgument, withAi: true);

        // The literal expectation is asserted first, so the cross-leg comparison below can never
        // pass just because both legs drifted the same way.
        Assert.Equal(ExpectedCreationFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);

        // Both calls persist Human — an omitted argument is the defaulted Human, never a NULL row.
        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("Human", omitted.StoredMode);

        // The second seat is left open for a human in both shapes.
        Assert.Null(explicitHuman.Game.BlackSlotToken);
        Assert.Null(omitted.Game.BlackSlotToken);
    }

    /// <summary>
    /// Joining, with an AI wired: all three representations join byte-identically. The Computer
    /// join guard keys on the discriminator alone, so an explicit Human game, a game whose
    /// discriminator was never assigned, and a legacy NULL row must all take the pre-existing
    /// join path — no 409, second seat filled, game activated, one save, one broadcast.
    /// </summary>
    [Fact]
    public async Task JoinGameAsync_WithAiWired_AllThreeHumanRepresentationsAreByteIdentical()
    {
        var explicitHuman = await RunJoinLegAsync(HumanRepresentation.ExplicitHuman, withAi: true);
        var omitted = await RunJoinLegAsync(HumanRepresentation.OmittedDefault, withAi: true);
        var legacyNull = await RunJoinLegAsync(HumanRepresentation.LegacyNull, withAi: true);

        Assert.Equal(ExpectedJoinFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, legacyNull.BehaviorFingerprint);

        // The stored row is left exactly as it was found: the legacy NULL row is not silently
        // backfilled to Human in memory — it simply behaves as Human.
        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("Human", omitted.StoredMode);
        Assert.Equal("NULL", legacyNull.StoredMode);

        Assert.NotNull(legacyNull.Game.BlackSlotToken);
    }

    /// <summary>
    /// Move submission, with an AI wired: all three representations produce a byte-identical
    /// single ply, and the AI — present, registered, and armed with a fully legal Black reply —
    /// is never consulted. This is the sharpest isolation fact: after White's ply the game is
    /// Active and it is Black's turn, so every other precondition for a computer reply holds;
    /// only the Human/NULL discriminator stands between the human's move and an AI answer, and
    /// it must stand for all three representations alike.
    /// </summary>
    [Fact]
    public async Task SubmitMoveAsync_WithAiWired_AllThreeRepresentationsAreByteIdenticalAndNeverConsultAi()
    {
        var explicitHuman = await RunHumanPlyLegAsync(HumanRepresentation.ExplicitHuman, withAi: true);
        var omitted = await RunHumanPlyLegAsync(HumanRepresentation.OmittedDefault, withAi: true);
        var legacyNull = await RunHumanPlyLegAsync(HumanRepresentation.LegacyNull, withAi: true);

        Assert.Equal(ExpectedPlyFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, legacyNull.BehaviorFingerprint);

        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("Human", omitted.StoredMode);
        Assert.Equal("NULL", legacyNull.StoredMode);

        // Exactly the human's ply, no reply attached, for every representation.
        Assert.Single(explicitHuman.Game.Moves);
        Assert.Single(omitted.Game.Moves);
        Assert.Single(legacyNull.Game.Moves);
        Assert.Equal(PlayerColor.Black, legacyNull.Game.Turn);
    }

    // ---------------------------------------------------------------------------------------------
    // Facts 4-6: no IChessAi is registered in the DI container the service is resolved from.
    // The expected fingerprints are the same literals as above, which is the point: the
    // composition shape cannot perturb Human-mode behavior in either direction.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Creation, with no AI registered: the explicit Human call and the defaulted call are still
    /// byte-identical to each other — and to the with-AI fingerprints of fact 1, since the
    /// presence of the AI seam cannot matter on a path that never consults it.
    /// </summary>
    [Fact]
    public async Task CreateGameAsync_WithoutAi_ExplicitHumanAndOmittedAreByteIdentical()
    {
        var explicitHuman = await RunCreationLegAsync(CreationCall.ExplicitHuman, withAi: false);
        var omitted = await RunCreationLegAsync(CreationCall.OmittedArgument, withAi: false);

        Assert.Equal(ExpectedCreationFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);

        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("Human", omitted.StoredMode);
        Assert.Null(omitted.Game.BlackSlotToken);
    }

    /// <summary>
    /// Joining, with no AI registered: all three representations still join byte-identically,
    /// matching the with-AI fingerprints of fact 2.
    /// </summary>
    [Fact]
    public async Task JoinGameAsync_WithoutAi_AllThreeHumanRepresentationsAreByteIdentical()
    {
        var explicitHuman = await RunJoinLegAsync(HumanRepresentation.ExplicitHuman, withAi: false);
        var omitted = await RunJoinLegAsync(HumanRepresentation.OmittedDefault, withAi: false);
        var legacyNull = await RunJoinLegAsync(HumanRepresentation.LegacyNull, withAi: false);

        Assert.Equal(ExpectedJoinFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, legacyNull.BehaviorFingerprint);

        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("Human", omitted.StoredMode);
        Assert.Equal("NULL", legacyNull.StoredMode);
        Assert.Equal(GameStatus.Active, legacyNull.Game.Status);
    }

    /// <summary>
    /// Move submission, with no AI registered: all three representations still produce the same
    /// byte-identical single ply, matching the with-AI fingerprints of fact 3. This leg also pins
    /// the fail-safe configuration on its own terms: a service built without the AI must behave
    /// exactly like one built with it whenever the discriminator says Human.
    /// </summary>
    [Fact]
    public async Task SubmitMoveAsync_WithoutAi_AllThreeHumanRepresentationsAreByteIdentical()
    {
        var explicitHuman = await RunHumanPlyLegAsync(HumanRepresentation.ExplicitHuman, withAi: false);
        var omitted = await RunHumanPlyLegAsync(HumanRepresentation.OmittedDefault, withAi: false);
        var legacyNull = await RunHumanPlyLegAsync(HumanRepresentation.LegacyNull, withAi: false);

        Assert.Equal(ExpectedPlyFingerprint(), explicitHuman.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, omitted.BehaviorFingerprint);
        Assert.Equal(explicitHuman.BehaviorFingerprint, legacyNull.BehaviorFingerprint);

        Assert.Equal("Human", explicitHuman.StoredMode);
        Assert.Equal("NULL", legacyNull.StoredMode);
        Assert.Single(legacyNull.Game.Moves);
        Assert.Equal(PlayerColor.Black, legacyNull.Game.Turn);
    }

    // ---------------------------------------------------------------------------------------------
    // Scenario legs
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs the creation scenario for one leg. The service is composed through a real DI
    /// container — with or without an <see cref="IChessAi"/> registered — exactly as a
    /// composition root would hand it over, and is then asked to create a Human game.
    /// </summary>
    private static async Task<HumanOutcome> RunCreationLegAsync(CreationCall call, bool withAi)
    {
        var repository = Substitute.For<IGameRepository>();
        var rulesEngine = Substitute.For<IChessRulesEngine>();
        var notifier = Substitute.For<IGameNotifier>();
        var chessAi = withAi ? Substitute.For<IChessAi>() : null;

        var sut = ComposeThroughDi(repository, rulesEngine, notifier, chessAi);

        var game = call == CreationCall.ExplicitHuman
            ? await sut.CreateGameAsync(OpponentMode.Human)
            : await sut.CreateGameAsync();

        // Creation persists exactly once and notifies nobody — identical for both legs.
        await repository.Received(1).AddAsync(game);
        await repository.Received(1).SaveChangesAsync();
        await notifier.DidNotReceive().NotifyGameUpdatedAsync(Arg.Any<Game>());

        // No rules-engine work happens at creation, whatever is wired.
        _ = rulesEngine.DidNotReceive().TryApplyMove(
            Arg.Any<string>(), Arg.Any<PlayerColor>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<PromotionPieceType?>());

        // And no AI work either, even with the AI registered in the container.
        if (chessAi is not null)
        {
            chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        }

        return new HumanOutcome(game, HumanBehaviorFingerprint(game), StoredMode(game));
    }

    /// <summary>
    /// Runs the join scenario for one leg: a game in <see cref="GameStatus.WaitingForPlayer2"/>
    /// carrying the given representation of the Human discriminator, joined through a
    /// DI-composed service.
    /// </summary>
    private static async Task<HumanOutcome> RunJoinLegAsync(HumanRepresentation representation, bool withAi)
    {
        var repository = Substitute.For<IGameRepository>();
        var rulesEngine = Substitute.For<IChessRulesEngine>();
        var notifier = Substitute.For<IGameNotifier>();
        var chessAi = withAi ? Substitute.For<IChessAi>() : null;

        var game = NewHumanGame(representation, GameStatus.WaitingForPlayer2, blackSlotToken: null);
        repository.GetByIdAsync(game.Id).Returns(game);

        var sut = ComposeThroughDi(repository, rulesEngine, notifier, chessAi);
        var joined = await sut.JoinGameAsync(game.Id);

        // The pre-existing join flow, untouched: second seat filled, game activated, one save,
        // one broadcast — never the Computer join guard's 409.
        Assert.Equal(GameStatus.Active, joined.Status);
        Assert.NotNull(joined.BlackSlotToken);
        await repository.Received(1).SaveChangesAsync();
        await notifier.Received(1).NotifyGameUpdatedAsync(joined);

        if (chessAi is not null)
        {
            chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
        }

        return new HumanOutcome(joined, HumanBehaviorFingerprint(joined), StoredMode(joined));
    }

    /// <summary>
    /// Runs the move-submission scenario for one leg: White plays e2-e4 on an Active game
    /// carrying the given representation of the Human discriminator. Every other precondition
    /// for a computer reply is deliberately made to hold after the ply (game still Active, turn
    /// on Black, AI registered and armed with a legal Black reply), so the discriminator is the
    /// only thing that can keep the AI out of the position — and must, for all three legs.
    /// </summary>
    private static async Task<HumanOutcome> RunHumanPlyLegAsync(HumanRepresentation representation, bool withAi)
    {
        var repository = Substitute.For<IGameRepository>();
        var rulesEngine = Substitute.For<IChessRulesEngine>();
        var notifier = Substitute.For<IGameNotifier>();
        var chessAi = withAi ? Substitute.For<IChessAi>() : null;

        var game = NewHumanGame(representation, GameStatus.Active, blackSlotToken: BlackToken);
        repository.GetByIdWithMovesAsync(game.Id).Returns(game);

        // Captured BEFORE the service runs: SubmitMoveAsync mutates this very instance, so
        // evaluating game.CurrentFen after the call would observe the post-ply FEN rather than
        // the input the rules engine was actually called with.
        var startingFen = game.CurrentFen;

        StubWhitePly(rulesEngine, startingFen);

        if (chessAi is not null)
        {
            // The armed reply: if the Human guard ever leaks, this shows up as a second applied
            // ply and a different fingerprint, not merely as a silent consultation.
            StubBlackReply(rulesEngine);
            chessAi.ChooseMove(AfterWhitePlyFen, PlayerColor.Black).Returns(new ChosenMove
            {
                FromSquare = "e7",
                ToSquare = "e5",
            });
        }

        var sut = ComposeThroughDi(repository, rulesEngine, notifier, chessAi);
        var updated = await sut.SubmitMoveAsync(game.Id, WhiteToken, "e2", "e4", null);

        // Exactly the human's ply: one engine consultation, one save, one notification, and —
        // when an AI is wired — zero consultations of it and no Black ply applied.
        _ = rulesEngine.Received(1).TryApplyMove(startingFen, PlayerColor.White, "e2", "e4", null);
        await repository.Received(1).SaveChangesAsync();
        await notifier.Received(1).NotifyGameUpdatedAsync(updated);

        if (chessAi is not null)
        {
            chessAi.DidNotReceive().ChooseMove(Arg.Any<string>(), Arg.Any<PlayerColor>());
            _ = rulesEngine.DidNotReceive().TryApplyMove(AfterWhitePlyFen, PlayerColor.Black, "e7", "e5", null);
        }

        return new HumanOutcome(updated, HumanBehaviorFingerprint(updated), StoredMode(updated));
    }

    private static void StubWhitePly(IChessRulesEngine rulesEngine, string startingFen)
    {
        rulesEngine.TryApplyMove(startingFen, PlayerColor.White, "e2", "e4", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "e4",
                ResultingFen = AfterWhitePlyFen,
                IsCheck = false,
            });
    }

    private static void StubBlackReply(IChessRulesEngine rulesEngine)
    {
        rulesEngine.TryApplyMove(AfterWhitePlyFen, PlayerColor.Black, "e7", "e5", null).Returns(
            new MoveApplicationResult
            {
                IsLegal = true,
                San = "e5",
                ResultingFen = AfterBlackPlyFen,
                IsCheck = false,
            });
    }

    // ---------------------------------------------------------------------------------------------
    // Composition and fixtures
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Composes the service through a real <see cref="ServiceCollection"/>/provider, mirroring
    /// what a composition root does: the AI is either registered alongside the other
    /// dependencies or left out entirely, and <see cref="GameService"/> is resolved — never
    /// hand-constructed — so the optional seam is exercised exactly as DI would fill it.
    /// </summary>
    private static GameService ComposeThroughDi(
        IGameRepository repository,
        IChessRulesEngine rulesEngine,
        IGameNotifier notifier,
        IChessAi? chessAi)
    {
        var services = new ServiceCollection();
        services.AddSingleton(repository);
        services.AddSingleton(rulesEngine);
        services.AddSingleton(notifier);

        if (chessAi is not null)
        {
            services.AddSingleton(chessAi);
        }

        services.AddSingleton<GameService>();

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<GameService>();
    }

    /// <summary>
    /// A Human-mode game carrying the given representation of the discriminator. The
    /// representation is applied to the property itself so the three legs differ in exactly one
    /// thing: how "two humans" is spelled on the row.
    /// </summary>
    private static Game NewHumanGame(HumanRepresentation representation, GameStatus status, Guid? blackSlotToken)
    {
        var game = new Game
        {
            Id = Guid.NewGuid(),
            WhiteSlotToken = WhiteToken,
            BlackSlotToken = blackSlotToken,
            CurrentFen = ChessConstants.StartingFen,
            Turn = PlayerColor.White,
            Status = status,
            HalfmoveClock = 0,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
        };

        switch (representation)
        {
            case HumanRepresentation.ExplicitHuman:
                game.OpponentMode = OpponentMode.Human;
                break;

            case HumanRepresentation.LegacyNull:
                game.OpponentMode = null;
                break;

            case HumanRepresentation.OmittedDefault:
                // Deliberately left untouched: the entity's own initializer supplies Human, which
                // is exactly what a game created through the defaulted CreateGameAsync() call
                // reads back as.
                break;
        }

        return game;
    }

    // ---------------------------------------------------------------------------------------------
    // Fingerprinting
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The discriminator exactly as stored — the value a database read would hand back, before
    /// any normalization. "<c>NULL</c>" is the legacy pre-column row.
    /// </summary>
    private static string StoredMode(Game game) => game.OpponentMode?.ToString() ?? "NULL";

    /// <summary>
    /// The discriminator every consumer actually behaves on: a legacy <see langword="null"/> row
    /// normalizes to <see cref="OpponentMode.Human"/>, never to a third "unknown" mode.
    /// </summary>
    private static OpponentMode EffectiveMode(Game game) => game.OpponentMode ?? OpponentMode.Human;

    /// <summary>
    /// A deterministic, byte-comparable rendering of every observable field of a game's
    /// Human-mode behavior: effective mode, lifecycle status, result and reason, board, side to
    /// move, halfmove clock, both seats, and the full move ledger. Minted Guids and timestamps
    /// are the only per-run-random values, so the seats render as occupied/empty rather than as
    /// the token itself, and move timestamps are omitted.
    /// </summary>
    private static string HumanBehaviorFingerprint(Game game) => string.Join(
        '|',
        $"effectiveMode={EffectiveMode(game)}",
        $"status={game.Status}",
        $"result={game.Result?.ToString() ?? "NULL"}",
        $"reason={game.ResultReason?.ToString() ?? "NULL"}",
        $"fen={game.CurrentFen}",
        $"turn={game.Turn}",
        $"halfmove={game.HalfmoveClock}",
        $"whiteSeat={(game.WhiteSlotToken is null ? "empty" : "seated")}",
        $"blackSeat={(game.BlackSlotToken is null ? "empty" : "seated")}",
        $"moves=[{string.Join(";", game.Moves.Select(m =>
            $"{m.MoveNumber}:{m.PlyColor}:{m.San}:{m.FromSquare}-{m.ToSquare}:{m.PromotionPiece?.ToString() ?? "-"}:{m.ResultingFen}:{m.IsCheck}:{m.IsCheckmate}"))}]");

    /// <summary>The literal expected fingerprint of a newly created Human game.</summary>
    private static string ExpectedCreationFingerprint() => string.Join(
        '|',
        "effectiveMode=Human",
        "status=WaitingForPlayer2",
        "result=NULL",
        "reason=NULL",
        $"fen={ChessConstants.StartingFen}",
        "turn=White",
        "halfmove=0",
        "whiteSeat=seated",
        "blackSeat=empty",
        "moves=[]");

    /// <summary>The literal expected fingerprint of a joined Human game, for every representation.</summary>
    private static string ExpectedJoinFingerprint() => string.Join(
        '|',
        "effectiveMode=Human",
        "status=Active",
        "result=NULL",
        "reason=NULL",
        $"fen={ChessConstants.StartingFen}",
        "turn=White",
        "halfmove=0",
        "whiteSeat=seated",
        "blackSeat=seated",
        "moves=[]");

    /// <summary>
    /// The literal expected fingerprint of a Human game after White's e2-e4 and nothing else —
    /// no computer reply attached, whatever is wired into the container.
    /// </summary>
    private static string ExpectedPlyFingerprint() => string.Join(
        '|',
        "effectiveMode=Human",
        "status=Active",
        "result=NULL",
        "reason=NULL",
        $"fen={AfterWhitePlyFen}",
        "turn=Black",
        "halfmove=0",
        "whiteSeat=seated",
        "blackSeat=seated",
        $"moves=[1:White:e4:e2-e4:-:{AfterWhitePlyFen}:False:False]");
}
