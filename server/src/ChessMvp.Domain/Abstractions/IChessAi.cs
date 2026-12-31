using ChessMvp.Domain.Entities;

namespace ChessMvp.Domain.Abstractions;

/// <summary>
/// The strength-agnostic seam through which the computer player selects the move it plays.
/// <para>
/// This is the *choosing* counterpart to <see cref="IChessRulesEngine"/>, which owns what is
/// <i>legal</i>: the rules engine decides which moves exist in a position, and an
/// <see cref="IChessAi"/> implementation decides which one is played. Keeping the two concerns on
/// separate seams is what makes the strength of the computer player a replaceable implementation
/// detail instead of a domain concept.
/// </para>
/// <para>
/// The contract deliberately exposes no strength, skill level, search depth, time budget, or
/// configuration knobs. A one-ply heuristic, a future minimax with alpha-beta pruning, or an
/// externally served engine are all implementation swaps behind this same signature; no consumer
/// may branch on the concrete type of the resolved implementation, and no consumer may infer
/// anything about the strength of the move from the shape of the answer.
/// </para>
/// <para>
/// Implementations are stateless and FEN-in/answer-out, mirroring
/// <see cref="IChessRulesEngine"/>, so they can be reasoned about in isolation and reused across
/// requests without hidden conversation state. Until the heuristic implementation and its
/// composition-root registration land, nothing in the runtime resolves this abstraction: it is an
/// additive, internal contract with zero runtime effect.
/// </para>
/// </summary>
/// <remarks>
/// <para>Every implementation is bound by three invariants:</para>
/// <list type="number">
/// <item>
/// <b>Deterministic.</b> For a given position and side to move, the same implementation always
/// returns the same <see cref="ChosenMove"/> — or the same absence of one. Randomness, wall-clock
/// time, ambient configuration, or iteration order of an unordered collection may never influence
/// the answer. Determinism is what makes the computer's reply reproducible in tests and in replay,
/// and it is why a caller never needs to snapshot engine state to trust the result.
/// </item>
/// <item>
/// <b>Total.</b> The method answers every input it can be handed; it never throws and never hangs.
/// A malformed FEN, a position with no legal moves, a position that is already decided, or a
/// position the implementation cannot search for any reason must all resolve to either a
/// <see cref="ChosenMove"/> or <see langword="null"/> within bounded work. Because the answer is
/// always present, the caller's reply branch stays a single null check rather than a try/catch.
/// </item>
/// <item>
/// <b>Legal by construction.</b> A non-null answer is guaranteed to be a legal move for the side
/// to move in the given position, exactly as <see cref="IChessRulesEngine"/> would accept it —
/// including a non-null <see cref="ChosenMove.Promotion"/> whenever the move is a promotion.
/// Consumers do not re-validate the choice; accountability for legality sits with the
/// implementation, which must only ever return a move that is legal in the input position. If no
/// legal move qualifies, the answer is <see langword="null"/>, never an illegal or best-effort
/// move.
/// </item>
/// </list>
/// <para>
/// <b>Fail-empty convention.</b> This seam mirrors how <see cref="IChessRulesEngine"/> reports
/// unusable input: <c>TryApplyMove</c> answers "no" with <see cref="MoveApplicationResult.IsLegal"/>
/// set to <see langword="false"/> plus a <see cref="MoveFailureReason"/> instead of throwing, and
/// <c>GetLegalDestinations</c> answers an unusable FEN with an empty set. <see cref="IChessAi"/>
/// follows the same convention in the choosing direction: unusable input, a terminal position, and
/// a position with no qualifying legal move all collapse into the one empty answer —
/// <see langword="null"/> — which callers read as "the computer has no move to make". That is a
/// distinct, non-exceptional outcome, not an error, and it must be reported without throwing for
/// any input the domain can produce.
/// </para>
/// </remarks>
public interface IChessAi
{
    /// <summary>
    /// Chooses the move the computer plays for <paramref name="sideToMove"/> in the position
    /// described by <paramref name="fen"/>.
    /// </summary>
    /// <param name="fen">
    /// The FEN of the position to choose from. Treated as read-only; implementations must not
    /// mutate or retain it.
    /// </param>
    /// <param name="sideToMove">
    /// The color the computer is playing. Callers pass the game's side to move, so the answer is
    /// a move for that color.
    /// </param>
    /// <returns>
    /// The chosen move, or <see langword="null"/> when no qualifying move exists for the position,
    /// as described by the fail-empty convention in the type-level remarks.
    /// </returns>
    ChosenMove? ChooseMove(string fen, PlayerColor sideToMove);
}
