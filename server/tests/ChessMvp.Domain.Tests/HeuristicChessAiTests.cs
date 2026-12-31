using System.Collections;
using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Services;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// The pinned facts about <see cref="HeuristicChessAi"/>'s one-ply scoring behaviour: the
/// material table, the tactical and positional terms, and the total-order tie-break that keeps
/// the choice deterministic.
/// <para>
/// Each fact drives the AI through a <see cref="ScriptedRulesEngine"/> that answers with exactly
/// the moves and move results the fact needs, so every candidate's score is a known quantity and
/// the expected winner follows from the documented weights alone. Wherever practical the expected
/// winner also holds the alphabetically later move key, so a fact can only pass on its scores and
/// never by accident of the tie-break.
/// </para>
/// </summary>
public class HeuristicChessAiTests
{
    // ==== Material table ================================================================

    [Fact]
    public void ChooseMove_QueenCapture_IsPreferredOverPawnCapture()
    {
        // A rook on d4 can take a queen on h4 or a pawn on d8. Both target squares sit on the
        // edge, so the only difference between the candidates is the captured piece's table
        // value: the queen (900) has to beat the pawn (100) despite the later move key.
        const string fen = "3p4/8/1k6/8/3R3q/8/8/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "d4", "h4", "d8")
            .LegalMove(fen, "d4", "h4", "3p4/8/1k6/8/7R/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d4", "d8", "3R4/8/1k6/8/7q/8/8/4K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "d4", "h4");
    }

    [Fact]
    public void ChooseMove_RookCapture_IsPreferredOverBishopCapture()
    {
        // Same shape as the queen fact, one step down the table: capturing the rook (500) beats
        // capturing the bishop (330) with both targets on zero-weight edge squares.
        const string fen = "3b4/8/1k6/8/3R3r/8/8/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "d4", "h4", "d8")
            .LegalMove(fen, "d4", "h4", "3b4/8/1k6/8/7R/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d4", "d8", "3R4/8/1k6/8/7r/8/8/4K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "d4", "h4");
    }

    [Fact]
    public void ChooseMove_BishopCapture_OutweighsKnightCapture()
    {
        // The tightest ordering in the table: a bishop (330) is worth ten points more than a
        // knight (320). With every other term equalized, those ten points alone decide, so a
        // flat or shuffled table fails here even though the knight's move key sorts first.
        const string fen = "3n4/8/1k6/8/3R3b/8/8/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "d4", "h4", "d8")
            .LegalMove(fen, "d4", "h4", "3n4/8/1k6/8/7R/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d4", "d8", "3R4/8/1k6/8/7b/8/8/4K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "d4", "h4");
    }

    [Fact]
    public void ChooseMove_CapturingAPawn_OutweighsCheckAndCentralization()
    {
        // The cheapest capture in the table (a pawn, 100) must still outweigh the heaviest
        // combination of small terms the mover can assemble: a check (50) plus the knight's
        // full weight on the best square in the position (d4, 12) — 62 in total. The pawn grab
        // wins with the alphabetically later key, so only its material can be carrying it.
        const string fen = "6p1/8/4k3/8/8/5N2/8/4K1R1 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "g1", "g8")
            .Destinations(fen, "f3", "d4")
            .LegalMove(fen, "g1", "g8", "6R1/8/4k3/8/8/5N2/8/4K3 b - - 0 1")
            .LegalMove(fen, "f3", "d4", "6p1/8/4k3/8/3N4/8/8/4K1R1 b - - 0 1", isCheck: true);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "g1", "g8");
    }

    [Fact]
    public void ChooseMove_EnPassantCapture_ScoresFullPawnValue()
    {
        // The pawn on d5 can take the e5 pawn en passant or simply push to d6. The target square
        // e6 is empty, so the capture is only visible to the scorer through the en passant rule;
        // both squares carry the same weight (8) and the same single-rank advance, so the full
        // pawn value (100) is the whole difference — and it decides against the earlier key.
        const string fen = "8/k7/8/3Pp3/8/8/8/4K3 w - e6 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "d5", "e6", "d6")
            .LegalMove(fen, "d5", "e6", "8/k7/4P3/8/8/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d5", "d6", "8/k7/3P4/4p3/8/8/8/4K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "d5", "e6");
    }

    [Fact]
    public void ChooseMove_Promotion_PromotesToQueenOverEveryUnderpromotion()
    {
        // A pawn on e7 promotes. The four options differ only by the promoted piece's value minus
        // the pawn's, so the queen (900 - 100) must beat the rook (400), the bishop (230) and the
        // knight (220) — and the chosen promotion has to carry the piece, not just the squares.
        const string fen = "k7/4P3/8/8/8/8/8/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "e7", "e8")
            .PromotionMove(fen, "e7", "e8")
            .LegalMove(fen, "e7", "e8", "k7/4Q3/8/8/8/8/8/4K3 b - - 0 1", PromotionPieceType.Queen)
            .LegalMove(fen, "e7", "e8", "k7/4R3/8/8/8/8/8/4K3 b - - 0 1", PromotionPieceType.Rook)
            .LegalMove(fen, "e7", "e8", "k7/4B3/8/8/8/8/8/4K3 b - - 0 1", PromotionPieceType.Bishop)
            .LegalMove(fen, "e7", "e8", "k7/4N3/8/8/8/8/8/4K3 b - - 0 1", PromotionPieceType.Knight);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "e7", "e8", PromotionPieceType.Queen);
    }

    // ==== Tactical terms ================================================================

    [Fact]
    public void ChooseMove_Checkmate_DominatesAQueenCapture()
    {
        // The rook capture is worth 900 points of material; the mating move wins nothing but
        // ends the game. Checkmate has to outrank every other term of every candidate combined,
        // so b2-h8 is chosen over a1xa8 even though the capture's key sorts first.
        const string fen = "q7/8/7k/8/8/8/1Q6/R3K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "a1", "a8")
            .Destinations(fen, "b2", "h8")
            .LegalMove(fen, "a1", "a8", "R7/8/7k/8/8/8/1Q6/4K3 b - - 0 1")
            .LegalMove(fen, "b2", "h8", "7Q/8/7k/8/8/8/8/R3K3 b - - 0 1", isCheck: true, isCheckmate: true);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "b2", "h8");
    }

    [Fact]
    public void ChooseMove_CheckBonus_DecidesBetweenOtherwiseEqualMoves()
    {
        // Both knights step to an equally central square (c3 and f3 both weigh 8) and neither
        // takes anything, so the candidates differ only by the check flag. The checking move
        // must win on its check bonus alone, from the alphabetically later square.
        const string fen = "8/8/4k3/8/8/8/8/1N2K1N1 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "b1", "c3")
            .Destinations(fen, "g1", "f3")
            .LegalMove(fen, "b1", "c3", "8/8/4k3/8/8/2N5/8/4K1N1 b - - 0 1")
            .LegalMove(fen, "g1", "f3", "8/8/4k3/8/8/5N2/8/1N2K3 b - - 0 1", isCheck: true);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "g1", "f3");
    }

    [Fact]
    public void ChooseMove_WhenMaterialAhead_RejectsStalemateAndFiftyMoveDraws()
    {
        // White is up 1300 points of material, so a draw freezes a winning position. The rook
        // lift to c4 scores a mere two centrality points, yet it must beat the stalemate (which
        // forfeits 500 captured points plus the whole balance plus a hundred more) and the
        // fifty-move draw (which forfeits 100 captured points plus the balance). Without those
        // forfeits the material grabs would win, so this only passes if both draw terms bite.
        const string fen = "3p2kr/8/8/8/R6R/8/8/3QK3 w - - 99 60";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "a4", "c4")
            .Destinations(fen, "d1", "d8")
            .Destinations(fen, "h4", "h8")
            .LegalMove(fen, "a4", "c4", "3p2kr/8/8/8/2R4R/8/8/3QK3 b - - 100 61")
            .LegalMove(fen, "d1", "d8", "3Q2kr/8/8/8/R6R/8/8/4K3 b - - 100 61", isFiftyMoveDraw: true)
            .LegalMove(fen, "h4", "h8", "3p2kR/8/8/8/R7/8/8/3QK3 b - - 100 61", isStalemate: true);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "a4", "c4");
    }

    [Fact]
    public void ChooseMove_WhenMaterialBehind_PrefersStalemateOverMaterialGain()
    {
        // The same stalemate term read from the losing side: White is down 680 points, so
        // stalemating is worth +580 while the best alternative — a knight grabbing a pawn on g5
        // for 100 plus 4 of centrality — scores 104. The losing side steers into the draw.
        const string fen = "3qr1k1/8/8/6p1/8/5N2/8/4K2R w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "h1", "h8")
            .Destinations(fen, "f3", "g5")
            .LegalMove(fen, "h1", "h8", "3qr1kR/8/8/6p1/8/5N2/8/4K3 b - - 0 1", isStalemate: true)
            .LegalMove(fen, "f3", "g5", "3qr1k1/8/8/6N1/8/8/8/4K2R b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "h1", "h8");
    }

    // ==== Positional terms ==============================================================

    [Fact]
    public void ChooseMove_CenterControl_WeighsSquaresByDistanceAndByPieceType()
    {
        // Three quiet moves: the knight to c3 (weight 8, knights take it in full), the same
        // knight to the edge a3 (weight 0) and the rook to the equally heavy c4 (weight 8, but
        // rooks take only a quarter of it, i.e. 2). The winner has to be the centralized knight,
        // which pins both the by-distance square weights and the by-piece weighting — a rook that
        // read the full weight would tie and then win the tie-break with its lower key.
        const string fen = "7k/8/8/8/R7/8/8/1N2K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "b1", "a3", "c3")
            .Destinations(fen, "a4", "c4")
            .LegalMove(fen, "b1", "c3", "7k/8/8/8/R7/2N5/8/4K3 b - - 0 1")
            .LegalMove(fen, "b1", "a3", "7k/8/8/8/R7/N7/8/4K3 b - - 0 1")
            .LegalMove(fen, "a4", "c4", "7k/8/8/8/2R5/8/8/1N2K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "b1", "c3");
    }

    [Fact]
    public void ChooseMove_PawnAdvancement_RewardsEveryRankTowardPromotion()
    {
        // Two pawns, both stepping onto zero-weight edge files: the a-pawn gains one rank (6)
        // and the h-pawn gains two (12). The double push must win from the alphabetically later
        // square; if advancement were not scored, the a-pawn's lower key would take it.
        const string fen = "7k/8/8/P7/8/8/7P/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "a5", "a6")
            .Destinations(fen, "h2", "h4")
            .LegalMove(fen, "a5", "a6", "7k/8/P7/8/8/8/7P/4K3 b - - 0 1")
            .LegalMove(fen, "h2", "h4", "7k/8/8/P7/7P/8/8/4K3 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "h2", "h4");
    }

    [Fact]
    public void ChooseMove_Castling_IsPreferredOverEveryOrdinaryKingMove()
    {
        // Every ordinary king move is taxed: a flat penalty plus twice the weight of the square
        // it lands on (d1 and f1 cost 30, e2 costs 38). Castling carries the same tax but earns
        // its own bonus on top, so e1-g1 (+30) must beat all three quiet king moves — and it is
        // the alphabetically last of them, so the bonus alone can be carrying it.
        const string fen = "7k/8/8/8/8/8/8/4K2R w K - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "e1", "d1", "e2", "f1", "g1")
            .LegalMove(fen, "e1", "d1", "7k/8/8/8/8/8/8/3K3R b - - 0 1")
            .LegalMove(fen, "e1", "e2", "7k/8/8/8/8/8/4K3/7R b - - 0 1")
            .LegalMove(fen, "e1", "f1", "7k/8/8/8/8/8/8/5K1R b - - 0 1")
            .LegalMove(fen, "e1", "g1", "7k/8/8/8/8/8/8/5RK1 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "e1", "g1");
    }

    // ==== Mobility and exposure =========================================================

    [Fact]
    public void ChooseMove_RestrictingOpponentReplies_IsPreferred()
    {
        // Both knights step to an equally central square, so the candidates differ only in what
        // they leave the opponent: five legal replies after b1-c3, one after g1-f3. Each reply is
        // charged two points, so the restrictive move wins 6 to -2 from the later key.
        const string fen = "8/8/8/k7/8/8/8/1N2K1N1 w - - 0 1";
        const string afterKnightToC3 = "8/8/8/k7/8/2N5/8/4K1N1 b - - 0 1";
        const string afterKnightToF3 = "8/8/8/k7/8/5N2/8/1N2K3 b - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "b1", "c3")
            .Destinations(fen, "g1", "f3")
            .Destinations(afterKnightToC3, "a5", "a4", "a6", "b4", "b5", "b6")
            .Destinations(afterKnightToF3, "a5", "a6")
            .LegalMove(fen, "b1", "c3", afterKnightToC3)
            .LegalMove(fen, "g1", "f3", afterKnightToF3);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "g1", "f3");
    }

    [Fact]
    public void ChooseMove_LeavingARookEnPrise_IsChargedAgainstTheMove()
    {
        // The knight capture on c3 scores 108 (a pawn plus 8 of centrality) but leaves the a1
        // rook capturable by the a8 rook in the resulting position; the quiet knight move to f3
        // scores 8 and leaves nothing hanging. Both positions offer the opponent exactly one
        // reply, so the only difference is the exposure term: the rook (500) charged at a
        // discount turns 108 into -144, and the safe move wins.
        const string fen = "r6k/8/8/8/8/2p5/8/RN2K1N1 w - - 0 1";
        const string afterKnightTakesC3 = "r6k/8/8/8/8/2N5/8/R3K1N1 b - - 0 1";
        const string afterKnightToF3 = "r6k/8/8/8/8/2p2N2/8/RN2K3 b - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "b1", "c3")
            .Destinations(fen, "g1", "f3")
            .Destinations(afterKnightTakesC3, "a8", "a1")
            .Destinations(afterKnightToF3, "a8", "a7")
            .LegalMove(fen, "b1", "c3", afterKnightTakesC3)
            .LegalMove(fen, "g1", "f3", afterKnightToF3);

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "g1", "f3");
    }

    // ==== Total-order tie-break and determinism =========================================

    [Fact]
    public void ChooseMove_EqualScores_TieBreaksByFromSquareThenToSquare()
    {
        // Three rook moves, all quiet, all landing on zero-weight edge squares and all leaving
        // the opponent nothing to do — three candidates that score exactly zero. The choice must
        // fall to the lowest move key: a1-a8 beats a1-h1 on the to-square (a8 < h1) and beats
        // b7-a7 on the from-square (a1 < b7), even though a7 sorts before a8 — so the fact fails
        // if the tie-break ever compares the to-square first.
        const string fen = "8/1R6/6k1/8/8/8/4K3/R7 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "a1", "a8", "h1")
            .Destinations(fen, "b7", "a7")
            .LegalMove(fen, "a1", "a8", "R7/1R6/6k1/8/8/8/4K3/8 b - - 0 1")
            .LegalMove(fen, "a1", "h1", "8/1R6/6k1/8/8/8/4K3/7R b - - 0 1")
            .LegalMove(fen, "b7", "a7", "8/R7/6k1/8/8/8/4K3/R7 b - - 0 1");

        var chosen = new HeuristicChessAi(engine).ChooseMove(fen, PlayerColor.White);

        AssertChosen(chosen, "a1", "a8");
    }

    [Fact]
    public void ChooseMove_IsDeterministic_RegardlessOfDestinationEnumerationOrder()
    {
        // Four rook moves from d4 to the four zero-weight edges of its file and rank: four
        // candidates that all score exactly zero, so the answer is decided purely by the
        // tie-break. The scripted engine hands back its destination set in a different order on
        // every call, and every one of the repeated answers must be the same move.
        const string fen = "8/6k1/8/8/3R4/8/8/4K3 w - - 0 1";

        var engine = new ScriptedRulesEngine()
            .Destinations(fen, "d4", "a4", "d1", "d8", "h4")
            .LegalMove(fen, "d4", "a4", "8/6k1/8/8/R7/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d4", "d1", "8/6k1/8/8/8/8/8/3RK3 b - - 0 1")
            .LegalMove(fen, "d4", "d8", "3R4/6k1/8/8/8/8/8/4K3 b - - 0 1")
            .LegalMove(fen, "d4", "h4", "8/6k1/8/8/7R/8/8/4K3 b - - 0 1");

        var ai = new HeuristicChessAi(engine);

        ChosenMove? expected = null;
        for (var call = 0; call < 25; call++)
        {
            var chosen = ai.ChooseMove(fen, PlayerColor.White);

            Assert.NotNull(chosen);
            expected ??= chosen;
            Assert.Equal(expected, chosen);
        }

        AssertChosen(expected, "d4", "a4");
    }

    // ==== Assertions and scripting ======================================================

    private static void AssertChosen(
        ChosenMove? chosen,
        string fromSquare,
        string toSquare,
        PromotionPieceType? promotion = null)
    {
        Assert.NotNull(chosen);
        Assert.Equal(fromSquare, chosen.FromSquare);
        Assert.Equal(toSquare, chosen.ToSquare);
        Assert.Equal(promotion, chosen.Promotion);
    }

    /// <summary>
    /// An <see cref="IChessRulesEngine"/> that answers only with what a fact has scripted, so a
    /// candidate's score is exactly the sum of the terms the fact means to exercise.
    /// <para>
    /// Unscripted destinations answer as an empty set (that piece simply has no moves), while an
    /// unscripted move application throws — the AI treats a throwing candidate as unscorable and
    /// skips it, which keeps a mis-scripted fact loud in review rather than silently green.
    /// </para>
    /// </summary>
    private sealed class ScriptedRulesEngine : IChessRulesEngine
    {
        private static readonly IReadOnlySet<string> NoSquares = new HashSet<string>();

        private readonly Dictionary<string, RotatingSet> _destinations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, MoveApplicationResult> _applications = new(StringComparer.Ordinal);
        private readonly HashSet<string> _promotionMoves = new(StringComparer.Ordinal);

        public ScriptedRulesEngine Destinations(string fen, string fromSquare, params string[] toSquares)
        {
            _destinations[DestinationKey(fen, fromSquare)] = new RotatingSet(toSquares);
            return this;
        }

        public ScriptedRulesEngine LegalMove(
            string fen,
            string fromSquare,
            string toSquare,
            string resultingFen,
            PromotionPieceType? promotion = null,
            bool isCheck = false,
            bool isCheckmate = false,
            bool isStalemate = false,
            bool isFiftyMoveDraw = false)
        {
            _applications[ApplicationKey(fen, fromSquare, toSquare, promotion)] = new MoveApplicationResult
            {
                IsLegal = true,
                San = $"{fromSquare}{toSquare}",
                ResultingFen = resultingFen,
                IsCheck = isCheck,
                IsCheckmate = isCheckmate,
                IsStalemate = isStalemate,
                IsFiftyMoveDraw = isFiftyMoveDraw,
            };

            return this;
        }

        public ScriptedRulesEngine PromotionMove(string fen, string fromSquare, string toSquare)
        {
            _promotionMoves.Add(MoveKey(fen, fromSquare, toSquare));
            return this;
        }

        public MoveApplicationResult TryApplyMove(
            string fen,
            PlayerColor sideToMove,
            string fromSquare,
            string toSquare,
            PromotionPieceType? promotion)
        {
            if (_applications.TryGetValue(ApplicationKey(fen, fromSquare, toSquare, promotion), out var result))
            {
                return result;
            }

            throw new InvalidOperationException(
                $"No scripted application for {fromSquare}-{toSquare} in this position.");
        }

        public IReadOnlySet<string> GetLegalDestinations(string fen, string fromSquare)
        {
            if (!_destinations.TryGetValue(DestinationKey(fen, fromSquare), out var destinations))
            {
                return NoSquares;
            }

            // Hand the set back and rotate it, so the next call enumerates the very same squares
            // in a different order: nothing in the AI may depend on the order of an unordered set.
            destinations.Rotate();
            return destinations;
        }

        public bool IsPromotionMove(string fen, string fromSquare, string toSquare) =>
            _promotionMoves.Contains(MoveKey(fen, fromSquare, toSquare));

        private static string DestinationKey(string fen, string fromSquare) =>
            $"{fen}|{Normalize(fromSquare)}";

        private static string MoveKey(string fen, string fromSquare, string toSquare) =>
            $"{fen}|{Normalize(fromSquare)}|{Normalize(toSquare)}";

        private static string ApplicationKey(
            string fen,
            string fromSquare,
            string toSquare,
            PromotionPieceType? promotion) =>
            $"{MoveKey(fen, fromSquare, toSquare)}|{(promotion is null ? "-" : promotion.ToString())}";

        private static string Normalize(string square) => square.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// An unordered destination set whose enumeration order changes from one retrieval to the
    /// next, standing in for the hash-ordered sets the real rules engine returns.
    /// </summary>
    private sealed class RotatingSet : IReadOnlySet<string>
    {
        private readonly string[] _items;
        private int _rotation;

        public RotatingSet(string[] items) => _items = items;

        public int Count => _items.Length;

        public void Rotate() => _rotation = (_rotation + 1) % Math.Max(1, _items.Length);

        public IEnumerator<string> GetEnumerator()
        {
            for (var index = 0; index < _items.Length; index++)
            {
                yield return _items[(index + _rotation) % _items.Length];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public bool Contains(string item) => _items.Contains(item, StringComparer.OrdinalIgnoreCase);

        public bool IsSubsetOf(IEnumerable<string> other) => AsSet().IsSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<string> other) => AsSet().IsSupersetOf(other);

        public bool IsProperSubsetOf(IEnumerable<string> other) => AsSet().IsProperSubsetOf(other);

        public bool IsProperSupersetOf(IEnumerable<string> other) => AsSet().IsProperSupersetOf(other);

        public bool Overlaps(IEnumerable<string> other) => AsSet().Overlaps(other);

        public bool SetEquals(IEnumerable<string> other) => AsSet().SetEquals(other);

        private HashSet<string> AsSet() => new(_items, StringComparer.OrdinalIgnoreCase);
    }
}
