using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Exceptions;
using ChessMvp.Domain.Services;
using NSubstitute;
using Xunit;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// Creation and join portions of the computer-opponent (solo) game flow.
///
/// These tests pin the sub-1 <see cref="GameService"/> behavior: creating a Computer-mode game
/// seats the AI opponent on Black immediately — minting its slot token at creation time — and
/// skips the <see cref="GameStatus.WaitingForPlayer2"/> phase entirely, while joining such a
/// game is rejected on the <see cref="OpponentMode"/> discriminator alone (the
/// <see cref="GameNotActiveException"/> that <c>GamesController.JoinGame</c> maps to
/// 409 Conflict).
///
/// Later flow stages — moves and game completion — are intentionally NOT authored here; they
/// belong to later subtasks.
/// </summary>
public class GameServiceComputerGameFlowTests
{
    private readonly IGameRepository _repository = Substitute.For<IGameRepository>();
    private readonly IChessRulesEngine _rulesEngine = Substitute.For<IChessRulesEngine>();
    private readonly IGameNotifier _notifier = Substitute.For<IGameNotifier>();
    private readonly GameService _sut;

    public GameServiceComputerGameFlowTests()
    {
        _sut = new GameService(_repository, _rulesEngine, _notifier);
    }

    /// <summary>
    /// A computer-mode game whose every joinability signal OTHER than the discriminator says
    /// "open seat": the Black slot is empty and the game is still WaitingForPlayer2. Only the
    /// <see cref="OpponentMode"/> discriminator marks it as the AI's game.
    /// </summary>
    private static Game NewComputerModeGameWithOpenLookingSeat() => new()
    {
        Id = Guid.NewGuid(),
        WhiteSlotToken = Guid.NewGuid(),
        BlackSlotToken = null,
        OpponentMode = OpponentMode.Computer,
        CurrentFen = ChessConstants.StartingFen,
        Turn = PlayerColor.White,
        Status = GameStatus.WaitingForPlayer2,
        CreatedUtc = DateTime.UtcNow,
        UpdatedUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task CreateGameAsync_ComputerMode_MintsAiBlackToken()
    {
        var game = await _sut.CreateGameAsync(OpponentMode.Computer);

        // The AI opponent is seated on Black at creation time: its slot token is minted here,
        // so nobody can ever claim that seat through the shareable join link.
        Assert.NotNull(game.BlackSlotToken);
        Assert.NotEqual(Guid.Empty, game.BlackSlotToken);
        Assert.NotEqual(game.WhiteSlotToken, game.BlackSlotToken);
        Assert.Equal(OpponentMode.Computer, game.OpponentMode);

        // The minted token travels with the game instance that is persisted, so the exact
        // value minted at creation is the one saved.
        await _repository.Received(1).AddAsync(Arg.Is<Game>(g => g.BlackSlotToken == game.BlackSlotToken));
        await _repository.Received(1).SaveChangesAsync();
    }

    [Fact]
    public async Task CreateGameAsync_ComputerMode_SkipsWaitingForPlayer2()
    {
        var game = await _sut.CreateGameAsync(OpponentMode.Computer);

        // A solo game is playable the moment it exists: it goes straight to Active and never
        // lingers in the waiting-for-a-second-player phase.
        Assert.Equal(GameStatus.Active, game.Status);
        Assert.NotEqual(GameStatus.WaitingForPlayer2, game.Status);

        // The rest of the baseline creation contract is unchanged by the mode.
        Assert.NotNull(game.WhiteSlotToken);
        Assert.Equal(ChessConstants.StartingFen, game.CurrentFen);
        Assert.Equal(PlayerColor.White, game.Turn);
    }

    [Fact]
    public async Task JoinGameAsync_ComputerModeGame_ConflictsOnDiscriminatorAlone()
    {
        // Every state check OTHER than the discriminator would allow this join: the Black slot
        // is empty and the status is WaitingForPlayer2. If joining still yields the 409, the
        // OpponentMode discriminator alone decided it.
        var game = NewComputerModeGameWithOpenLookingSeat();
        _repository.GetByIdAsync(game.Id).Returns(game);

        // GameNotActiveException is what the GamesController maps to 409 Conflict.
        var exception = await Assert.ThrowsAsync<GameNotActiveException>(() => _sut.JoinGameAsync(game.Id));

        // The computer-mode message proves the discriminator guard fired — not the generic
        // "already has two players / no longer accepting joins" inspection further down.
        Assert.Contains("computer opponent", exception.Message);
        Assert.DoesNotContain("already has two players", exception.Message);

        // The rejected join must leave the game untouched and persist nothing.
        Assert.Null(game.BlackSlotToken);
        Assert.Equal(GameStatus.WaitingForPlayer2, game.Status);
        await _repository.DidNotReceive().SaveChangesAsync();
        await _notifier.DidNotReceive().NotifyGameUpdatedAsync(Arg.Any<Game>());
    }

    [Fact]
    public async Task JoinGameAsync_NullDiscriminator_LegacyRowStillJoins()
    {
        // The complementary half of "the discriminator alone decides": rows written before the
        // OpponentMode column existed read back as null, which must normalize to the Human
        // (two-player) behavior and keep joining — the empty-seat signals still govern.
        var game = NewComputerModeGameWithOpenLookingSeat();
        game.OpponentMode = null;
        _repository.GetByIdAsync(game.Id).Returns(game);

        var result = await _sut.JoinGameAsync(game.Id);

        Assert.Equal(GameStatus.Active, result.Status);
        Assert.NotNull(result.BlackSlotToken);
        await _repository.Received(1).SaveChangesAsync();
    }
}
