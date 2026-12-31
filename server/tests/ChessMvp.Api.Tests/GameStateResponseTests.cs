using System.Text.Json;
using System.Text.Json.Serialization;
using ChessMvp.Api.Contracts;
using ChessMvp.Domain.Entities;

namespace ChessMvp.Api.Tests;

/// <summary>
/// Pins the read-site normalization of the nullable per-game opponent-mode discriminator
/// (<see cref="Game.OpponentMode"/>) as it is mapped into the API contract
/// (<see cref="GameStateResponse"/>).
///
/// The backing column was introduced additively (see the AddOpponentModeToGame migration), so a
/// legacy row written before the discriminator existed reads back as <c>null</c>. These tests
/// prove that the mapping normalizes <c>null</c> to <see cref="OpponentMode.Human"/> — the
/// pre-existing two-player behavior — at the read site, and never leaks <c>null</c> to API
/// consumers. They deliberately construct the <see cref="Game"/> entity directly (no database,
/// no column default, no backfill) so the only thing that can produce the asserted value is the
/// <c>?? OpponentMode.Human</c> coalescing in <see cref="GameStateResponse.FromGame"/>.
/// </summary>
public sealed class GameStateResponseTests
{
    private static Game NewGame() => new()
    {
        Id = Guid.NewGuid(),
        WhiteSlotToken = Guid.NewGuid(),
    };

    [Fact]
    public void FromGame_NullOpponentMode_NormalizesToHuman()
    {
        // A legacy pre-migration row: the OpponentMode column was added additively as NULLABLE,
        // so a row written before the discriminator existed materializes as null on read. The
        // read site must normalize it to the pre-existing two-player behavior — Human — rather
        // than surfacing a third "unknown" mode or leaking null to API consumers.
        var game = NewGame();
        game.OpponentMode = null;

        var response = GameStateResponse.FromGame(game, yourColor: PlayerColor.White);

        Assert.Equal(OpponentMode.Human, response.OpponentMode);
    }

    [Fact]
    public void FromGame_NullOpponentMode_NeverLeaksNullToConsumers()
    {
        // The response property is a non-nullable OpponentMode, so the compiler already forbids
        // null; this test pins that contract from the consumer's side by reading the property
        // off a legacy-row mapping and asserting a definite (non-default-in-spirit) value.
        var game = NewGame();
        game.OpponentMode = null;

        var response = GameStateResponse.FromGame(game, yourColor: null);

        // Round-tripping through the nullable discriminator must yield a defined mode.
        Assert.NotNull(response.OpponentMode);
        Assert.Equal(OpponentMode.Human, response.OpponentMode);
    }

    [Fact]
    public void FromGame_ComputerOpponentMode_RoundTripsUnchanged()
    {
        // An explicitly persisted non-null discriminator must pass through the mapping
        // untouched: the normalization is a fallback for null only, never a rewriter of
        // stored values.
        var game = NewGame();
        game.OpponentMode = OpponentMode.Computer;

        var response = GameStateResponse.FromGame(game, yourColor: PlayerColor.White);

        Assert.Equal(OpponentMode.Computer, response.OpponentMode);
    }

    [Fact]
    public void FromGame_ExplicitHumanOpponentMode_RoundTripsUnchanged()
    {
        // The explicit Human case must be indistinguishable from the normalized null case —
        // both are Human on the wire — which is what keeps legacy rows and new rows
        // behaviorally identical.
        var game = NewGame();
        game.OpponentMode = OpponentMode.Human;

        var response = GameStateResponse.FromGame(game, yourColor: PlayerColor.Black);

        Assert.Equal(OpponentMode.Human, response.OpponentMode);
    }

    [Fact]
    public void FromGame_NullOpponentMode_SerializesAsHumanOpponentTypeOnTheWire()
    {
        // End-to-end check of what an API consumer actually receives: the discriminator is
        // serialized under the wire name "opponentType" (see client/src/types/gameTypes.ts, the
        // declared single source of truth for this contract) with the string value "Human",
        // exactly like every other enum on this contract via the shared JsonStringEnumConverter.
        var game = NewGame();
        game.OpponentMode = null;

        var response = GameStateResponse.FromGame(game, yourColor: PlayerColor.White);

        var options = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() },
        };
        var json = JsonSerializer.Serialize(response, options);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.True(root.TryGetProperty("opponentType", out var opponentType), json);
        Assert.Equal(JsonValueKind.String, opponentType.ValueKind);
        Assert.Equal(nameof(OpponentMode.Human), opponentType.GetString());
    }

    [Fact]
    public void FromGame_ComputerOpponentMode_SerializesAsComputerOpponentTypeOnTheWire()
    {
        var game = NewGame();
        game.OpponentMode = OpponentMode.Computer;

        var response = GameStateResponse.FromGame(game, yourColor: PlayerColor.White);

        var options = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() },
        };
        var json = JsonSerializer.Serialize(response, options);

        using var document = JsonDocument.Parse(json);

        Assert.True(document.RootElement.TryGetProperty("opponentType", out var opponentType), json);
        Assert.Equal(nameof(OpponentMode.Computer), opponentType.GetString());
    }

    [Fact]
    public void FromGame_NullOpponentMode_DoesNotMutateThePersistedRow()
    {
        // Normalization is read-site only: mapping a legacy row into the contract must not
        // rewrite the entity in place (which EF change tracking would otherwise turn into an
        // UPDATE, i.e. a silent backfill of historical data).
        var game = NewGame();
        game.OpponentMode = null;

        _ = GameStateResponse.FromGame(game, yourColor: PlayerColor.White);

        Assert.Null(game.OpponentMode);
    }
}
