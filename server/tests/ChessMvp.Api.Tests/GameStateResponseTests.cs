using System.Text.Json;
using System.Text.Json.Serialization;
using ChessMvp.Api.Contracts;
using ChessMvp.Api.Controllers;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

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
/// <para>
/// The second half of the class drives each response-emitting action of
/// <c>GamesController</c> (create / join / get / move — this API has no resign endpoint)
/// directly, against a hand-rolled <see cref="StubGameService"/> that hands back a
/// <see cref="Game"/> the test fully controls. That keeps them container-free unit tests while
/// still pinning, per path, that the response's <c>opponentType</c> is serialized under exactly
/// that wire name and that its value is derived from the returned game state — the server's
/// stored discriminator — and never echoed from anything the client sent.
/// </para>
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
    public void FromGame_NullOpponentMode_YourColorOmitted_StillNormalizesToHuman()
    {
        // The read-site normalization must not depend on which caller is reading: the SignalR
        // notifier maps games with yourColor: null (spectator/other-player payloads), and those
        // consumers must see the same normalized mode, never null.
        var game = NewGame();
        game.OpponentMode = null;

        var response = GameStateResponse.FromGame(game, yourColor: null);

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

    // ---------------------------------------------------------------------------------------------
    // Controller-path coverage: create / join / get / move (no resign endpoint exists)
    // ---------------------------------------------------------------------------------------------
    //
    // Every action on GamesController that returns a game state builds it exclusively via
    // GameStateResponse.FromGame, so the "opponentType" wire value must come from the Game the
    // service hands back — the server's stored state — never from any request value. Each test
    // below drives the real controller action against a StubGameService returning a Game the
    // test controls, then asserts both the DTO value and the serialized wire field. The stub
    // can deliberately hand back a game whose stored discriminator DISAGREES with what the
    // client asked for, because that disagreement is exactly what distinguishes "derived from
    // server state" from "echoed from the request".

    /// <summary>
    /// Mirrors the serializer configuration Program.cs installs for the API host (web defaults
    /// plus the shared JsonStringEnumConverter), so the assertions below describe the real wire
    /// format rather than a test-only variant of it.
    /// </summary>
    private static readonly JsonSerializerOptions ApiWireOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static GamesController NewController(IGameService gameService, Guid? playerToken = null)
    {
        // GetGame/SubmitMove read the X-Player-Token header off Request, so every controller
        // invocation needs at least a bare HttpContext; the header is only populated when a
        // test wants to exercise the token-resolving branch of TryResolveColor.
        var httpContext = new DefaultHttpContext();
        if (playerToken is not null)
        {
            httpContext.Request.Headers["X-Player-Token"] = playerToken.Value.ToString();
        }

        return new GamesController(gameService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    /// <summary>
    /// Serializes a bare <see cref="GameStateResponse"/> the way the API host would and returns
    /// the value found under the wire name "opponentType". Asserts the property exists, is a
    /// string, and that the C# property name ("opponentMode") never leaks onto the wire next to
    /// it — the wire name must be exactly "opponentType".
    /// </summary>
    private static string OpponentTypeOnTheWire(GameStateResponse gameState)
    {
        var json = JsonSerializer.Serialize(gameState, ApiWireOptions);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.True(root.TryGetProperty("opponentType", out var opponentType), json);
        Assert.False(root.TryGetProperty("opponentMode", out _), json);
        Assert.Equal(JsonValueKind.String, opponentType.ValueKind);

        return opponentType.GetString()!;
    }

    /// <summary>
    /// Same as <see cref="OpponentTypeOnTheWire"/>, for the wrapper responses (create/join) in
    /// which the game state — and therefore "opponentType" — is nested under a named property.
    /// </summary>
    private static string NestedOpponentTypeOnTheWire<TResponse>(TResponse response, string gameStatePropertyName)
    {
        var json = JsonSerializer.Serialize(response, ApiWireOptions);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // The wrapper itself must not grow an "opponentType" member: the field belongs to the
        // nested game state, at the exact place the client already reads it.
        Assert.False(root.TryGetProperty("opponentType", out _), json);
        Assert.True(root.TryGetProperty(gameStatePropertyName, out var gameState), json);
        Assert.True(gameState.TryGetProperty("opponentType", out var opponentType), json);
        Assert.Equal(JsonValueKind.String, opponentType.ValueKind);

        return opponentType.GetString()!;
    }

    [Fact]
    public async Task CreateGame_WithoutRequestBody_PassesHumanDefaultToService_AndSerializesHumanOpponentType()
    {
        // No body at all: the controller falls back to the Human default when calling the
        // service, and the response's opponentType is read back from the game the service
        // returned — here a legacy row with a null discriminator — normalizing to Human.
        var game = NewGame();
        game.OpponentMode = null;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service);

        var actionResult = await controller.CreateGame(request: null);

        Assert.Equal(OpponentMode.Human, Assert.Single(service.CreateRequests));

        var created = Assert.IsType<CreatedAtActionResult>(actionResult.Result);
        var body = Assert.IsType<CreateGameResponse>(created.Value);
        Assert.Equal(OpponentMode.Human, body.GameState.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Human), NestedOpponentTypeOnTheWire(body, "gameState"));
    }

    [Fact]
    public async Task CreateGame_ResponseOpponentTypeComesFromServerState_NotFromClientRequest()
    {
        // The client asks for a Human opponent while the stored server state of the game the
        // service returns says Computer. The request value does reach the service (which is what
        // persists it) but it is never echoed into the response: "opponentType" is derived from
        // the returned game state alone, so the response must report Computer.
        var game = NewGame();
        game.OpponentMode = OpponentMode.Computer;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service);

        var actionResult = await controller.CreateGame(new CreateGameRequest { Opponent = OpponentMode.Human });

        Assert.Equal(OpponentMode.Human, Assert.Single(service.CreateRequests));

        var created = Assert.IsType<CreatedAtActionResult>(actionResult.Result);
        var body = Assert.IsType<CreateGameResponse>(created.Value);
        Assert.Equal(OpponentMode.Computer, body.GameState.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Computer), NestedOpponentTypeOnTheWire(body, "gameState"));
    }

    [Fact]
    public async Task JoinGame_LegacyNullOpponentMode_SerializesHumanOpponentType()
    {
        var game = NewGame();
        game.OpponentMode = null;
        game.BlackSlotToken = Guid.NewGuid();
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service);

        var actionResult = await controller.JoinGame(game.Id);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var body = Assert.IsType<JoinGameResponse>(ok.Value);
        Assert.Equal(OpponentMode.Human, body.GameState.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Human), NestedOpponentTypeOnTheWire(body, "gameState"));
    }

    [Fact]
    public async Task GetGame_ServerStateComputer_WithPlayerToken_SerializesComputerOpponentType()
    {
        var game = NewGame();
        game.OpponentMode = OpponentMode.Computer;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service, playerToken: game.WhiteSlotToken);

        var actionResult = await controller.GetGame(game.Id);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var body = Assert.IsType<GameStateResponse>(ok.Value);
        Assert.Equal(PlayerColor.White, body.YourColor);
        Assert.Equal(OpponentMode.Computer, body.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Computer), OpponentTypeOnTheWire(body));
    }

    [Fact]
    public async Task GetGame_LegacyNullOpponentMode_WithoutPlayerToken_SerializesHumanOpponentType()
    {
        // Anonymous read (no X-Player-Token): yourColor stays null, which must not change the
        // normalization of the discriminator the server state carries.
        var game = NewGame();
        game.OpponentMode = null;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service, playerToken: null);

        var actionResult = await controller.GetGame(game.Id);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var body = Assert.IsType<GameStateResponse>(ok.Value);
        Assert.Null(body.YourColor);
        Assert.Equal(OpponentMode.Human, body.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Human), OpponentTypeOnTheWire(body));
    }

    [Fact]
    public async Task SubmitMove_ServerStateComputer_SerializesComputerOpponentType()
    {
        var game = NewGame();
        game.OpponentMode = OpponentMode.Computer;
        game.Status = GameStatus.Active;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service, playerToken: game.WhiteSlotToken);

        var actionResult = await controller.SubmitMove(game.Id, new MoveRequest("e2", "e4", null));

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var body = Assert.IsType<GameStateResponse>(ok.Value);
        Assert.Equal(OpponentMode.Computer, body.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Computer), OpponentTypeOnTheWire(body));
    }

    [Fact]
    public async Task SubmitMove_LegacyNullOpponentMode_SerializesHumanOpponentType()
    {
        // A legacy row that just received a ply: the move response must normalize the null
        // discriminator exactly like every other read site, never surfacing null.
        var game = NewGame();
        game.OpponentMode = null;
        game.Status = GameStatus.Active;
        var service = new StubGameService { GameToReturn = game };
        var controller = NewController(service, playerToken: game.WhiteSlotToken);

        var actionResult = await controller.SubmitMove(game.Id, new MoveRequest("e2", "e4", null));

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var body = Assert.IsType<GameStateResponse>(ok.Value);
        Assert.Equal(OpponentMode.Human, body.OpponentMode);
        Assert.Equal(nameof(OpponentMode.Human), OpponentTypeOnTheWire(body));
    }

    [Fact]
    public void CreateGameRequest_BindsOpponentOnly_ClientSuppliedOpponentTypeIsNotBound()
    {
        // A client cannot influence the opponent through the response-only name "opponentType":
        // deserializing a create body that uses it binds no member of the request DTO (the
        // shared serializer settings skip unmapped JSON properties), so the request falls back
        // to the Human default and only the documented "opponent" member carries the choice.
        var opponentTypeOnly =
            JsonSerializer.Deserialize<CreateGameRequest>("{\"opponentType\":\"Computer\"}", ApiWireOptions);
        Assert.NotNull(opponentTypeOnly);
        Assert.Equal(OpponentMode.Human, opponentTypeOnly.Opponent);

        var opponentRequest =
            JsonSerializer.Deserialize<CreateGameRequest>("{\"opponent\":\"Computer\"}", ApiWireOptions);
        Assert.NotNull(opponentRequest);
        Assert.Equal(OpponentMode.Computer, opponentRequest.Opponent);

        // And the request DTO itself never emits an "opponentType" member either: that name is
        // owned by GameStateResponse alone.
        var requestJson =
            JsonSerializer.Serialize(new CreateGameRequest { Opponent = OpponentMode.Computer }, ApiWireOptions);
        Assert.Contains("\"opponent\"", requestJson);
        Assert.DoesNotContain("opponentType", requestJson);
    }

    /// <summary>
    /// Hand-rolled stand-in for <see cref="IGameService"/>: no mocking library and no database —
    /// it simply hands back whatever <see cref="Game"/> the test configured, which is precisely
    /// what lets each test control the server state a controller action must derive its
    /// response from. It also records the opponent mode the create path asked the service to
    /// persist, so tests can pin that the request reaches the service while the response never
    /// echoes it.
    /// </summary>
    private sealed class StubGameService : IGameService
    {
        public required Game GameToReturn { get; init; }

        public List<OpponentMode> CreateRequests { get; } = [];

        public Task<Game> CreateGameAsync(OpponentMode opponentMode = OpponentMode.Human)
        {
            CreateRequests.Add(opponentMode);
            return Task.FromResult(GameToReturn);
        }

        public Task<Game> JoinGameAsync(Guid gameId) => Task.FromResult(GameToReturn);

        public Task<Game> GetGameAsync(Guid gameId) => Task.FromResult(GameToReturn);

        public Task<Game> SubmitMoveAsync(
            Guid gameId,
            Guid slotToken,
            string fromSquare,
            string toSquare,
            PromotionPieceType? promotion)
            => Task.FromResult(GameToReturn);

        public Task<IReadOnlyList<Move>> GetMoveHistoryAsync(Guid gameId)
            => Task.FromResult<IReadOnlyList<Move>>(Array.Empty<Move>());
    }
}
