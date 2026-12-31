using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;

namespace ChessMvp.Domain.Services;

/// <summary>
/// The default <see cref="IChessAi"/> implementation: a deliberately shallow, fully deterministic
/// one-ply scorer that plays the move whose immediate consequence looks best.
/// <para>
/// It is the *choosing* counterpart to <see cref="IChessRulesEngine"/> and stays entirely behind
/// that seam: the rules engine supplies the legal moves, applies each candidate to obtain the
/// resulting position, and reports the check/checkmate/draw flags, while this class only ranks
/// what it is handed. No third-party chess types appear here, so the heuristic lives in the domain
/// layer with the rest of the game policy and stays independent of whichever rules-engine adapter
/// is composed in at the root.
/// </para>
/// <para>
/// "One ply" means every candidate is judged by the position it produces and nothing deeper:
/// material gained or promoted into, the tactical flags of the move, the square the piece lands
/// on, and a static reading of the opponent's options in the resulting position. There is no
/// recursion, no opponent model and no search tree, so the work per position is bounded by
/// (one rules-engine application plus one opponent reply scan) per legal move.
/// </para>
/// </summary>
/// <remarks>
/// <para>The score of a candidate is the sum of these terms, all from the mover's point of view:</para>
/// <list type="bullet">
/// <item>
/// <b>Material.</b> A fixed piece-value table: captures score the value of the captured piece
/// (en passant included) and promotions score the promoted piece's value minus the pawn's.
/// </item>
/// <item>
/// <b>Tactical.</b> Checkmate dominates every other term combined; a check earns a small bonus;
/// a candidate that stalemates the opponent is scored against the material balance, so the AI
/// steers away from stalemating a position it is winning and towards a draw when it is losing.
/// </item>
/// <item>
/// <b>Positional.</b> Central occupation weighted per piece type (knights and bishops want the
/// center most, rooks and the queen least), pawn advancement toward promotion, and king safety:
/// castling is rewarded while wandering king moves and centralizing the king are punished. Not
/// moving into check is not a term at all — legality, which already forbids it, is the rules
/// engine's job.
/// </item>
/// <item>
/// <b>Mobility and exposure.</b> The opponent's reply count in the resulting position is
/// penalized (preferring moves that restrict the opponent), and the most valuable piece the
/// opponent could then capture is charged at a discount, which approximates "don't leave pieces
/// en prise" without pretending to see a recapture.
/// </item>
/// </list>
/// <para>
/// <b>Determinism.</b> Nothing here reads the clock, randomness or ambient configuration, and no
/// unordered collection's iteration order is allowed to leak into the answer: the from-squares are
/// walked in board-index order, each piece's destinations are sorted before use, and the promotion
/// options of a promoting move are enumerated in <see cref="PromotionPieceType"/> order. Selection
/// is then an explicit total order — highest score first, ties broken by the candidate's move key
/// (from-square, then to-square, then promotion ordinal) compared ordinally. Two candidates can
/// never compare equal under that order, so the same position always yields the same
/// <see cref="ChosenMove"/>.
/// </para>
/// <para>
/// <b>Fail-empty and graceful degradation.</b> An unusable FEN, a side to move that disagrees with
/// the position, a terminal position and a position with no legal moves all collapse into the one
/// empty answer — <see langword="null"/> — as the <see cref="IChessAi"/> contract requires. Beyond
/// that, a failure is contained to the smallest unit that produced it: a square whose destinations
/// cannot be enumerated is skipped, and a candidate that cannot be scored is skipped, so one bad
/// input never takes a whole good position down with it. No exception ever escapes
/// <see cref="ChooseMove"/>.
/// </para>
/// <para>
/// The implementation is stateless and thread-safe: it holds only the rules engine it delegates
/// to, so a single instance can serve any number of concurrent positions.
/// </para>
/// </remarks>
public sealed class HeuristicChessAi : IChessAi
{
    // ---- Material table ---------------------------------------------------------------

    private const int PawnValue = 100;
    private const int KnightValue = 320;
    private const int BishopValue = 330;
    private const int RookValue = 500;
    private const int QueenValue = 900;

    // Kings are deliberately valued at zero: both sides always have exactly one, so a king's value
    // carries no information into a material comparison and would only inflate the numbers.
    private const int KingValue = 0;

    /// <summary>
    /// Maps a FEN piece symbol — <c>'P'</c>..<c>'K'</c> for White, <c>'p'</c>..<c>'k'</c> for
    /// Black — to its material value. The only place piece worth is defined; every term below
    /// reads its numbers from here.
    /// </summary>
    private static readonly IReadOnlyDictionary<char, int> PieceValues = new Dictionary<char, int>
    {
        ['P'] = PawnValue,
        ['N'] = KnightValue,
        ['B'] = BishopValue,
        ['R'] = RookValue,
        ['Q'] = QueenValue,
        ['K'] = KingValue,
        ['p'] = PawnValue,
        ['n'] = KnightValue,
        ['b'] = BishopValue,
        ['r'] = RookValue,
        ['q'] = QueenValue,
        ['k'] = KingValue,
    };

    // ---- Scoring weights ---------------------------------------------------------------

    // Large enough to outrank every other term of every other candidate summed together, yet far
    // from int.MaxValue so the remaining terms cannot overflow the total.
    private const int CheckmateBonus = 1_000_000_000;
    private const int CheckBonus = 50;
    private const int StalemateAversion = 100;
    private const int CastlingBonus = 60;
    private const int KingMovePenalty = 30;
    private const int PawnAdvanceBonusPerRank = 6;
    private const int OpponentReplyPenalty = 2;
    private const int HangingPieceDiscountPercent = 50;

    /// <summary>
    /// Centrality weight per square index (<c>rank * 8 + file</c>): 12 for the four true center
    /// squares down to 0 for the edges, so the positional terms reward central occupation by
    /// distance instead of by enumerating squares by name.
    /// </summary>
    private static readonly int[] CenterWeights = BuildCenterWeights();

    private static int[] BuildCenterWeights()
    {
        var weights = new int[64];

        for (var rank = 0; rank < 8; rank++)
        {
            for (var file = 0; file < 8; file++)
            {
                // Distance from the d4/e4/d5/e5 midpoint measured in half-files and half-ranks: 1
                // for a true center square, 7 for a corner.
                var distance = Math.Max(Math.Abs((file * 2) - 7), Math.Abs((rank * 2) - 7));
                weights[(rank * 8) + file] = (7 - distance) * 2;
            }
        }

        return weights;
    }

    private readonly IChessRulesEngine _rulesEngine;

    public HeuristicChessAi(IChessRulesEngine rulesEngine)
    {
        ArgumentNullException.ThrowIfNull(rulesEngine);
        _rulesEngine = rulesEngine;
    }

    /// <inheritdoc />
    public ChosenMove? ChooseMove(string fen, PlayerColor sideToMove)
    {
        if (string.IsNullOrWhiteSpace(fen) || !TryParsePiecePlacement(fen, out var placement))
        {
            return null;
        }

        try
        {
            var materialBalance = ComputeMaterialBalance(placement, sideToMove);
            MoveCandidate? bestCandidate = null;
            var bestScore = 0;

            foreach (var candidate in EnumerateLegalCandidates(fen, sideToMove, placement))
            {
                var score = TryScore(fen, sideToMove, materialBalance, candidate);
                if (score is null)
                {
                    continue;
                }

                // Total order: score descending, then move key ascending. Because the key is
                // unique per candidate, equal scores can never compare equal, which is what makes
                // the choice independent of enumeration order.
                if (bestCandidate is null
                    || score.Value > bestScore
                    || (score.Value == bestScore && string.CompareOrdinal(candidate.MoveKey, bestCandidate.MoveKey) < 0))
                {
                    bestCandidate = candidate;
                    bestScore = score.Value;
                }
            }

            return bestCandidate is null
                ? null
                : new ChosenMove
                {
                    FromSquare = bestCandidate.FromSquare,
                    ToSquare = bestCandidate.ToSquare,
                    Promotion = bestCandidate.Promotion,
                };
        }
        catch
        {
            // Totality invariant: an unexpected failure collapses into the empty answer.
            return null;
        }
    }

    // ---- Candidate enumeration ---------------------------------------------------------

    /// <summary>
    /// One legal move together with what the scorer needs to know about it.
    /// <para>
    /// <see cref="MoveKey"/> is the concatenation of from-square, to-square and the promotion
    /// ordinal (negative when the move is not a promotion). Both squares are two characters, so an
    /// ordinal string comparison of two keys is exactly the lexicographic comparison of
    /// (from-square, to-square, promotion) — a strict total order.
    /// </para>
    /// </summary>
    private sealed record MoveCandidate
    {
        public required string FromSquare { get; init; }

        public required string ToSquare { get; init; }

        public required int FromIndex { get; init; }

        public required int ToIndex { get; init; }

        public required PromotionPieceType? Promotion { get; init; }

        public required char MovingPiece { get; init; }

        public required char? CapturedPiece { get; init; }

        public required string MoveKey { get; init; }
    }

    /// <summary>
    /// Walks the board in index order and yields every legal move for <paramref name="sideToMove"/>,
    /// expanding a promoting move into one candidate per promotion piece. Legality is not
    /// re-derived here: a square is only offered if the rules engine reports a destination for it.
    /// </summary>
    private IEnumerable<MoveCandidate> EnumerateLegalCandidates(
        string fen,
        PlayerColor sideToMove,
        char?[] placement)
    {
        for (var fromIndex = 0; fromIndex < 64; fromIndex++)
        {
            var piece = placement[fromIndex];
            if (piece is null || !IsOwnPiece(piece.Value, sideToMove))
            {
                continue;
            }

            IReadOnlySet<string>? destinations;

            try
            {
                destinations = _rulesEngine.GetLegalDestinations(fen, ToSquareName(fromIndex));
            }
            catch
            {
                // One unreadable square is one unreadable square, not a failed position.
                continue;
            }

            if (destinations is null || destinations.Count == 0)
            {
                continue;
            }

            var fromSquare = ToSquareName(fromIndex);

            // The destination set is an unordered IReadOnlySet, so it is sorted before use to keep
            // the enumeration — and therefore the answer — independent of hash order.
            foreach (var toSquare in destinations
                .Select(NormalizeSquare)
                .Where(square => square.Length == 2)
                .OrderBy(square => square, StringComparer.Ordinal))
            {
                if (!TryToIndex(toSquare, out var toIndex))
                {
                    continue;
                }

                var capturedPiece = placement[toIndex];

                // Only a pawn can promote, and the rules engine stays the authority on whether this
                // particular pawn move does.
                var isPromotion = IsPawn(piece.Value)
                    && SafeIsPromotionMove(fen, fromSquare, toSquare);

                if (isPromotion)
                {
                    // Enum.GetValues returns the values in declaration order, i.e. ascending
                    // ordinal, so the promotion expansion is deterministic too.
                    foreach (var promotion in Enum.GetValues<PromotionPieceType>())
                    {
                        yield return CreateCandidate(
                            fromSquare, toSquare, fromIndex, toIndex, promotion, piece.Value, capturedPiece);
                    }
                }
                else
                {
                    yield return CreateCandidate(
                        fromSquare, toSquare, fromIndex, toIndex, null, piece.Value, capturedPiece);
                }
            }
        }
    }

    private bool SafeIsPromotionMove(string fen, string fromSquare, string toSquare)
    {
        try
        {
            return _rulesEngine.IsPromotionMove(fen, fromSquare, toSquare);
        }
        catch
        {
            return false;
        }
    }

    private static MoveCandidate CreateCandidate(
        string fromSquare,
        string toSquare,
        int fromIndex,
        int toIndex,
        PromotionPieceType? promotion,
        char movingPiece,
        char? capturedPiece) => new()
    {
        FromSquare = fromSquare,
        ToSquare = toSquare,
        FromIndex = fromIndex,
        ToIndex = toIndex,
        Promotion = promotion,
        MovingPiece = movingPiece,
        CapturedPiece = capturedPiece,
        MoveKey = $"{fromSquare}{toSquare}{(promotion is null ? -1 : (int)promotion)}",
    };

    // ---- Scoring -----------------------------------------------------------------------

    /// <summary>
    /// Scores a single candidate against the position it produces. Answers <see langword="null"/>
    /// — "skip this candidate" — when the move turns out not to be legal after all or when
    /// anything about scoring it fails, so one bad candidate can never sink the whole answer.
    /// </summary>
    private int? TryScore(
        string fen,
        PlayerColor sideToMove,
        int materialBalance,
        MoveCandidate candidate)
    {
        try
        {
            var result = _rulesEngine.TryApplyMove(
                fen, sideToMove, candidate.FromSquare, candidate.ToSquare, candidate.Promotion);

            if (!result.IsLegal || string.IsNullOrWhiteSpace(result.ResultingFen))
            {
                return null;
            }

            var score = 0;

            // Tactical terms: ending the game, or forcing the opponent to react.
            if (result.IsCheckmate)
            {
                score += CheckmateBonus;
            }

            if (result.IsCheck)
            {
                score += CheckBonus;
            }

            if (result.IsStalemate)
            {
                // Stalemate freezes the material balance in place, so it is worth exactly as much
                // as the position it abandons: a losing side should steer into it, a winning side
                // away from it.
                score -= materialBalance + StalemateAversion;
            }

            if (result.IsFiftyMoveDraw)
            {
                score -= Math.Max(0, materialBalance);
            }

            // Material terms.
            score += CaptureValue(candidate, sideToMove);
            score += PromotionValue(candidate);

            // Positional terms.
            var centerWeight = CenterWeights[candidate.ToIndex];
            score += CenterControlBonus(candidate, centerWeight);
            score += PawnAdvancementBonus(candidate, sideToMove);
            score += KingSafetyBonus(candidate, centerWeight);

            // Mobility and exposure terms, read off the position the move produces. A decided
            // position has no replies to measure and its score is already dominated above, so it
            // is skipped rather than interrogated.
            if (!result.IsCheckmate
                && !result.IsStalemate
                && !result.IsFiftyMoveDraw
                && TryParsePiecePlacement(result.ResultingFen, out var resultingPlacement))
            {
                var (replyCount, exposureValue) = MeasureOpponentOptions(
                    result.ResultingFen, resultingPlacement, sideToMove);

                score -= replyCount * OpponentReplyPenalty;
                score -= (exposureValue * HangingPieceDiscountPercent) / 100;
            }

            return score;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Counts the opponent's legal replies in the resulting position and finds the most valuable
    /// piece of ours those replies could capture — a one-ply stand-in for mobility and for "is
    /// anything left en prise".
    /// </summary>
    private (int ReplyCount, int ExposureValue) MeasureOpponentOptions(
        string resultingFen,
        char?[] resultingPlacement,
        PlayerColor sideToMove)
    {
        var replyCount = 0;
        var exposureValue = 0;

        for (var fromIndex = 0; fromIndex < 64; fromIndex++)
        {
            var piece = resultingPlacement[fromIndex];
            if (piece is null || IsOwnPiece(piece.Value, sideToMove))
            {
                continue;
            }

            IReadOnlySet<string>? destinations;

            try
            {
                destinations = _rulesEngine.GetLegalDestinations(resultingFen, ToSquareName(fromIndex));
            }
            catch
            {
                // Skip the unreadable piece; the rest of the reply scan still counts.
                continue;
            }

            if (destinations is null)
            {
                continue;
            }

            foreach (var destination in destinations)
            {
                replyCount++;

                var normalized = NormalizeSquare(destination);
                if (TryToIndex(normalized, out var toIndex)
                    && resultingPlacement[toIndex] is { } target
                    && IsOwnPiece(target, sideToMove))
                {
                    exposureValue = Math.Max(exposureValue, PieceValue(target));
                }
            }
        }

        return (replyCount, exposureValue);
    }

    /// <summary>Material of <paramref name="sideToMove"/> minus material of the opponent.</summary>
    private static int ComputeMaterialBalance(char?[] placement, PlayerColor sideToMove)
    {
        var balance = 0;

        for (var index = 0; index < 64; index++)
        {
            if (placement[index] is not { } piece)
            {
                continue;
            }

            balance += IsOwnPiece(piece, sideToMove) ? PieceValue(piece) : -PieceValue(piece);
        }

        return balance;
    }

    private static int CaptureValue(MoveCandidate candidate, PlayerColor sideToMove)
    {
        if (candidate.CapturedPiece is { } captured && !IsOwnPiece(captured, sideToMove))
        {
            return PieceValue(captured);
        }

        // A pawn that changes file onto an empty square is an en passant capture: the pawn it takes
        // is not on the destination square, so the placement lookup above cannot see it.
        if (IsPawn(candidate.MovingPiece) && candidate.FromSquare[0] != candidate.ToSquare[0])
        {
            return PawnValue;
        }

        return 0;
    }

    private static int PromotionValue(MoveCandidate candidate) =>
        candidate.Promotion is { } promotion ? MaterialValue(promotion) - PawnValue : 0;

    private static int MaterialValue(PromotionPieceType promotion) => promotion switch
    {
        PromotionPieceType.Queen => QueenValue,
        PromotionPieceType.Rook => RookValue,
        PromotionPieceType.Bishop => BishopValue,
        _ => KnightValue,
    };

    private static int CenterControlBonus(MoveCandidate candidate, int centerWeight)
    {
        if (IsKing(candidate.MovingPiece))
        {
            // A centralized king is an exposed king; that is scored where it belongs.
            return 0;
        }

        return char.ToLowerInvariant(candidate.MovingPiece) switch
        {
            'n' or 'b' => centerWeight,
            'p' or 'q' => centerWeight / 2,
            'r' => centerWeight / 4,
            _ => 0,
        };
    }

    private static int PawnAdvancementBonus(MoveCandidate candidate, PlayerColor sideToMove)
    {
        if (!IsPawn(candidate.MovingPiece))
        {
            return 0;
        }

        var ranksAdvanced = sideToMove == PlayerColor.White
            ? (candidate.ToIndex / 8) - (candidate.FromIndex / 8)
            : (candidate.FromIndex / 8) - (candidate.ToIndex / 8);

        return Math.Max(0, ranksAdvanced) * PawnAdvanceBonusPerRank;
    }

    private static int KingSafetyBonus(MoveCandidate candidate, int centerWeight)
    {
        if (!IsKing(candidate.MovingPiece))
        {
            return 0;
        }

        var bonus = -KingMovePenalty - (centerWeight * 2);

        // Castling is the only king move that travels two files, and it is the one king move worth
        // making on its own account.
        if (Math.Abs((candidate.ToIndex % 8) - (candidate.FromIndex % 8)) == 2)
        {
            bonus += CastlingBonus;
        }

        return bonus;
    }

    // ---- FEN and square helpers ---------------------------------------------------------

    /// <summary>
    /// Parses the piece-placement field of a FEN into a 64-entry array indexed by
    /// <c>rank * 8 + file</c> (rank 0 is rank <c>'1'</c>, file 0 is file <c>'a'</c>), holding the
    /// FEN symbol of the occupying piece or <see langword="null"/> for an empty square. Answers
    /// <see langword="false"/> for anything that is not a well-formed 8x8 placement so callers can
    /// fail empty instead of scoring nonsense.
    /// </summary>
    private static bool TryParsePiecePlacement(string fen, out char?[] placement)
    {
        placement = new char?[64];

        var rows = fen.Trim().Split(' ')[0].Split('/');
        if (rows.Length != 8)
        {
            return false;
        }

        for (var rowIndex = 0; rowIndex < 8; rowIndex++)
        {
            // FEN lists rank 8 first, so the first row belongs to the highest rank index.
            var rank = 7 - rowIndex;
            var file = 0;

            foreach (var symbol in rows[rowIndex])
            {
                if (symbol is >= '1' and <= '8')
                {
                    file += symbol - '0';
                    continue;
                }

                if (file > 7 || !PieceValues.ContainsKey(symbol))
                {
                    return false;
                }

                placement[(rank * 8) + file] = symbol;
                file++;
            }

            if (file != 8)
            {
                return false;
            }
        }

        return true;
    }

    private static string ToSquareName(int index) => new(
        new[] { (char)('a' + (index % 8)), (char)('1' + (index / 8)) });

    private static string NormalizeSquare(string square) => square.Trim().ToLowerInvariant();

    private static bool TryToIndex(string square, out int index)
    {
        index = -1;

        if (square.Length < 2)
        {
            return false;
        }

        var file = square[0];
        var rank = square[1];

        if (file is < 'a' or > 'h' || rank is < '1' or > '8')
        {
            return false;
        }

        index = ((rank - '1') * 8) + (file - 'a');
        return true;
    }

    // Uppercase symbols are White in a FEN, lowercase are Black.
    private static bool IsOwnPiece(char piece, PlayerColor sideToMove) =>
        char.IsUpper(piece) == (sideToMove == PlayerColor.White);

    private static bool IsPawn(char piece) => char.ToLowerInvariant(piece) == 'p';

    private static bool IsKing(char piece) => char.ToLowerInvariant(piece) == 'k';

    private static int PieceValue(char piece) => PieceValues.TryGetValue(piece, out var value) ? value : 0;
}
