using ChessMvp.Domain;
using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Services;
using ChessMvp.Infrastructure.ChessRulesEngine;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// Contract and selection facts for <see cref="HeuristicChessAi"/>.
/// <para>
/// Every fact drives the heuristic through the <see cref="IChessAi"/> seam rather than the concrete
/// type, so the facts double as a check that the implementation satisfies the seam's three
/// invariants: determinism (the same position and side always yield the same answer), totality
/// (every input resolves to a move or <see langword="null"/>, never an exception), and
/// legal-by-construction (a non-null answer is a move the rules engine itself accepts, promotion
/// piece included).
/// </para>
/// <para>
/// Positions that a real engine can adjudicate are played against
/// <see cref="GerasimleoChessRulesEngineAdapter"/>. The tie-break facts instead use the scripted
/// engine at the bottom of this class, because two candidates can only be made to score exactly
/// alike — the one situation in which the total order is observable through the public API — when
/// the rules-engine answers are under the test's control.
/// </para>
/// </summary>
public class HeuristicChessAiSelectionTests
{
    private readonly GerasimleoChessRulesEngineAdapter _rulesEngine = new();

    [Fact]
    public void ChooseMove_ThroughIChessAiContract_ReturnsLegalMoveForSideToMove()
    {
        // Resolving the heuristic as the seam it must satisfy is itself part of the contract:
        // consumers hold an IChessAi and never the concrete type.
        IChessAi sut = new HeuristicChessAi(_rulesEngine);

        var chosen = sut.ChooseMove(ChessConstants.StartingFen, PlayerColor.White);

        Assert.NotNull(chosen);

        // Legal by construction: the answer must be a well-formed algebraic from/to pair whose
        // destination the rules engine itself reports for the chosen origin.
        Assert.Matches("^[a-h][1-8]$", chosen!.FromSquare);
        Assert.Matches("^[a-h][1-8]$", chosen.ToSquare);

        var destinations = _rulesEngine.GetLegalDestinations(ChessConstants.StartingFen, chosen.FromSquare);
        Assert.Contains(
            destinations,
            square => string.Equals(square, chosen.ToSquare, StringComparison.OrdinalIgnoreCase));

        var application = _rulesEngine.TryApplyMove(
            ChessConstants.StartingFen,
            PlayerColor.White,
            chosen.FromSquare,
            chosen.ToSquare,
            chosen.Promotion);

        Assert.True(application.IsLegal);

        // The starting position offers no promotion, so the "promotion if and only if the chosen
        // move is one" half of the contract must answer null here.
        Assert.Null(chosen.Promotion);
    }

    [Fact]
    public void ChooseMove_SamePositionAskedRepeatedly_ReturnsTheSameMove()
    {
        IChessAi sut = new HeuristicChessAi(_rulesEngine);

        // One quiet opening position and one sharp one, for either color: the invariant has to hold
        // wherever the scores are close enough to be sensitive to ordering effects.
        const string blackToMoveFen = "rnbqkbnr/pppp1ppp/8/4p3/6P1/5P2/PPPPP2P/RNBQKBNR b KQkq g3 0 3";
        var positions = new[]
        {
            (ChessConstants.StartingFen, PlayerColor.White),
            (blackToMoveFen, PlayerColor.Black),
        };

        foreach (var (fen, sideToMove) in positions)
        {
            var first = sut.ChooseMove(fen, sideToMove);
            Assert.NotNull(first);

            for (var call = 0; call < 8; call++)
            {
                Assert.Equal(first, sut.ChooseMove(fen, sideToMove));
            }

            // The implementation is stateless, so a second instance — fresh, sharing nothing but
            // the rules engine — has to reach the identical decision for the identical position.
            var twin = new HeuristicChessAi(_rulesEngine);
            Assert.Equal(first, twin.ChooseMove(fen, sideToMove));
        }
    }

    [Fact]
    public void ChooseMove_TiedCandidates_PrefersTheLowestFromSquare()
    {
        // Two rooks on the edge files whose scripted answers make every term of the score tie at
        // zero. The h2 rook's destination is the lower to-square (h3 beats a4 there), so only the
        // from-square first half of the total order can explain the winner.
        const string fen = "7k/8/8/8/8/8/R6R/7K w - - 0 1";
        var engine = new ScriptedRulesEngine(fen)
            .WithDestinations("a2", "a4")
            .WithDestinations("h2", "h3");

        var sut = new HeuristicChessAi(engine);

        var chosen = sut.ChooseMove(fen, PlayerColor.White);

        Assert.NotNull(chosen);
        Assert.Equal("a2", chosen!.FromSquare);
        Assert.Equal("a4", chosen.ToSquare);
        Assert.Null(chosen.Promotion);
    }

    [Fact]
    public void ChooseMove_TiedCandidatesFromOneSquare_PrefersTheLowestToSquare()
    {
        // A single rook with three destinations that all score identically (the h-file carries no
        // centrality weight), so the second half of the total order — to-square ascending — is the
        // only thing that can pick the winner.
        const string fen = "7k/8/8/8/8/8/7R/7K w - - 0 1";
        var engine = new ScriptedRulesEngine(fen)
            .WithDestinations("h2", "h3", "h4", "h5");

        var sut = new HeuristicChessAi(engine);

        var chosen = sut.ChooseMove(fen, PlayerColor.White);

        Assert.NotNull(chosen);
        Assert.Equal("h2", chosen!.FromSquare);
        Assert.Equal("h3", chosen.ToSquare);
        Assert.Null(chosen.Promotion);
    }

    [Fact]
    public void ChooseMove_SideToMoveAlreadyCheckmated_ReturnsNull()
    {
        // Fool's Mate one ply after the mating queen lands: White is checkmated, so no legal move
        // exists to offer and the contract's fail-empty answer is the only acceptable outcome.
        const string fen = "rnb1kbnr/pppp1ppp/8/4p3/6Pq/5P2/PPPPP2P/RNBQKBNR w KQkq - 1 3";

        var chosen = new HeuristicChessAi(_rulesEngine).ChooseMove(fen, PlayerColor.White);

        Assert.Null(chosen);
    }

    [Fact]
    public void ChooseMove_SideToMoveAlreadyStalemated_ReturnsNull()
    {
        // Black's king is not in check but has no legal move, so the position is just as decided
        // as a checkmate: the contract requires the same empty answer, not an exception.
        const string fen = "7k/5Q2/6K1/8/8/8/8/8 b - - 1 1";

        var chosen = new HeuristicChessAi(_rulesEngine).ChooseMove(fen, PlayerColor.Black);

        Assert.Null(chosen);
    }

    [Fact]
    public void ChooseMove_UnusableFen_ReturnsNullInsteadOfThrowing()
    {
        var sut = new HeuristicChessAi(_rulesEngine);

        // Totality plus fail-empty: every one of these must collapse into the single empty answer,
        // and none of them may escape as an exception.
        string?[] unusableFens =
        {
            null,
            string.Empty,
            "   ",
            "not a fen",
            "8/8/8/8/8/8/8 w - - 0 1",                                  // seven ranks
            "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR/8 w - - 0 1", // nine ranks
            "8/8/8/8/8/8/8/8 w - - 0 1",                                // no pieces to move
        };

        foreach (var fen in unusableFens)
        {
            var chosen = sut.ChooseMove(fen!, PlayerColor.White);

            Assert.Null(chosen);
        }
    }

    [Fact]
    public void ChooseMove_ChosenPromotion_CarriesPromotionPieceAndStaysLegal()
    {
        // The pawn's only move is its promotion, so whatever the heuristic settles on has to be
        // one of the four promotion candidates — and the contract requires that such an answer
        // carries the promotion piece, because the move cannot be applied without one.
        const string fen = "k7/4P3/8/8/8/8/8/4K3 w - - 0 1";

        var chosen = new HeuristicChessAi(_rulesEngine).ChooseMove(fen, PlayerColor.White);

        Assert.NotNull(chosen);
        Assert.Equal("e7", chosen!.FromSquare);
        Assert.Equal("e8", chosen.ToSquare);
        Assert.True(_rulesEngine.IsPromotionMove(fen, chosen.FromSquare, chosen.ToSquare));
        Assert.NotNull(chosen.Promotion);

        // Legal by construction, promotion included: the rules engine must accept the answer as it
        // stands, with no consumer having to guess or supply the missing piece.
        var application = _rulesEngine.TryApplyMove(
            fen,
            PlayerColor.White,
            chosen.FromSquare,
            chosen.ToSquare,
            chosen.Promotion);

        Assert.True(application.IsLegal);
    }

    /// <summary>
    /// A fully scripted <see cref="IChessRulesEngine"/> used to engineer exact score ties between
    /// candidates: destinations are answered from a per-square script, every applied move is
    /// reported as legal with a caller-chosen resulting FEN, and no move is ever reported as a
    /// promotion. A square without a script answers an empty set, which mirrors the real engine's
    /// fail-empty behavior and keeps the scripted positions free of opponent replies to measure.
    /// </summary>
    private sealed class ScriptedRulesEngine : IChessRulesEngine
    {
        private readonly string _resultingFen;
        private readonly Dictionary<string, IReadOnlySet<string>> _destinations =
            new(StringComparer.OrdinalIgnoreCase);

        public ScriptedRulesEngine(string resultingFen) => _resultingFen = resultingFen;

        public ScriptedRulesEngine WithDestinations(string fromSquare, params string[] toSquares)
        {
            _destinations[fromSquare] = new HashSet<string>(toSquares, StringComparer.OrdinalIgnoreCase);
            return this;
        }

        public MoveApplicationResult TryApplyMove(
            string fen,
            PlayerColor sideToMove,
            string fromSquare,
            string toSquare,
            PromotionPieceType? promotion) => new()
        {
            IsLegal = true,
            ResultingFen = _resultingFen,
        };

        public IReadOnlySet<string> GetLegalDestinations(string fen, string fromSquare) =>
            _destinations.TryGetValue(fromSquare, out var destinations)
                ? destinations
                : new HashSet<string>();

        public bool IsPromotionMove(string fen, string fromSquare, string toSquare) => false;
    }
}
