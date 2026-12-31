using ChessMvp.Domain.Entities;

namespace ChessMvp.Domain.Abstractions;

/// <summary>
/// The move an <see cref="IChessAi"/> committed to for a single position.
/// <para>
/// The shape is deliberately strength-agnostic: it carries no score, evaluation, search depth,
/// node count, or timing information, because the only thing the domain needs from the computer
/// player is the move itself. Search telemetry belongs to the implementation, not to the seam, so
/// that replacing a heuristic engine with a minimax search cannot change this contract.
/// </para>
/// <para>
/// It likewise carries no derived state — no SAN and no resulting FEN. Those are products of
/// *applying* a move and therefore belong to <see cref="IChessRulesEngine"/>, which stays the
/// single authority on what a move does; <see cref="ChosenMove"/> only records what was chosen.
/// Consumers hand it straight back to the rules engine, which produces the SAN, resulting FEN, and
/// game-end flags.
/// </para>
/// </summary>
/// <remarks>
/// An immutable value object with structural equality, so two implementations that settle on the
/// same move produce equal instances and no consumer can tell — or needs to tell — which one chose it.
/// </remarks>
public sealed record ChosenMove
{
    /// <summary>
    /// The square the moved piece starts on, in algebraic notation (for example <c>"e2"</c>).
    /// </summary>
    public required string FromSquare { get; init; }

    /// <summary>
    /// The square the moved piece lands on, in algebraic notation (for example <c>"e4"</c>).
    /// </summary>
    public required string ToSquare { get; init; }

    /// <summary>
    /// The promotion piece, populated if and only if the chosen move is a promotion; otherwise
    /// <see langword="null"/>. Because a promotion cannot be applied without a promotion piece, a
    /// chosen promotion move must always carry one — the legal-by-construction invariant of
    /// <see cref="IChessAi"/> covers this field too.
    /// </summary>
    public PromotionPieceType? Promotion { get; init; }
}
