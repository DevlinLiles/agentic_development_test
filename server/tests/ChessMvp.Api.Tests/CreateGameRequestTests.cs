using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChessMvp.Api.Contracts;
using ChessMvp.Domain.Entities;
using ChessMvp.Domain.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ChessMvp.Api.Tests;

/// <summary>
/// Pins the create-game request contract (<see cref="CreateGameRequest"/>) against a client
/// that sends an <c>opponentType</c> property in the <c>POST /api/games</c> body.
///
/// <c>opponentType</c> is a response-only field owned by <see cref="GameStateResponse"/>. The
/// request DTO's single member is bound under the wire name <c>"opponent"</c>, the domain
/// service stores that bound value as the game's opponent-mode discriminator, and the
/// response's <c>opponentType</c> is read back from that stored server state — never from
/// anything the client sent. These tests prove each link in that chain:
/// <list type="bullet">
/// <item>the request wire name is exactly <c>"opponent"</c>, and no request member is ever
/// bound under the name <c>"opponentType"</c>;</item>
/// <item>a body property named <c>"opponentType"</c> binds nothing onto the DTO — the shared
/// serializer settings skip it as an unmapped member, so the <see cref="OpponentMode.Human"/>
/// default applies;</item>
/// <item>such a property therefore cannot influence the response's <c>opponentType</c>, which
/// always comes from the server-normalized opponent, and the client-supplied value is never
/// echoed back verbatim.</item>
/// </list>
/// The <c>CreateGame_*</c> cases exercise the real host — real MVC JSON model binding with the
/// exact <see cref="JsonStringEnumConverter"/> Program.cs registers, the real create-game
/// controller action and the real <see cref="GameStateResponse.FromGame"/> mapping — against a
/// recording in-memory <see cref="IGameService"/> fake, so they need no database. This class
/// deliberately stays out of <see cref="ChessApiCollection"/> for that reason.
/// </summary>
public sealed class CreateGameRequestTests
{
    // The serializer configuration the host applies to request and response bodies
    // (Program.cs: AddJsonOptions adds a JsonStringEnumConverter on top of the web defaults).
    // The hermetic (de)serialization cases below reuse it verbatim so they exercise exactly the
    // settings the API uses, rather than a near-miss of them.
    private static readonly JsonSerializerOptions HostJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    // --- Wire name: the request member is "opponent", and only "opponent" ----------------------

    [Fact]
    public void OpponentMember_IsBoundUnderExactlyTheWireNameOpponent()
    {
        // The contract's single request-side member must keep its pinned wire name: clients send
        // {"opponent": "Computer"} (see client/src/types/gameTypes.ts), so a silent rename here
        // would break every deployed client without any test noticing unless the name is pinned
        // explicitly.
        var member = typeof(CreateGameRequest).GetProperty(nameof(CreateGameRequest.Opponent));

        Assert.NotNull(member);
        Assert.Equal("opponent", member!.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name);
    }

    [Fact]
    public void RequestDto_ExposesNoMemberUnderTheOpponentTypeWireName()
    {
        // "opponentType" belongs to GameStateResponse alone. Walking EVERY public instance
        // property — with the camel-case name System.Text.Json would fall back to for an
        // unattributed member — means any future [JsonPropertyName("opponentType")] attribute,
        // or even a plain OpponentType property with no attribute at all, fails here no matter
        // what it is called in C#.
        var wireNames = typeof(CreateGameRequest)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .ToList();

        Assert.DoesNotContain("opponentType", wireNames);

        var onlyWireName = Assert.Single(wireNames);
        Assert.Equal("opponent", onlyWireName);
    }

    [Fact]
    public void Serialize_RequestDto_PutsTheMemberOnTheWireAsOpponentOnly()
    {
        var json = JsonSerializer.Serialize(
            new CreateGameRequest { Opponent = OpponentMode.Computer },
            HostJsonOptions);

        using var document = JsonDocument.Parse(json);

        // Exactly one member goes on the wire, named "opponent" — never "opponentType".
        var memberName = Assert.Single(document.RootElement.EnumerateObject().Select(m => m.Name));
        Assert.Equal("opponent", memberName);
        Assert.Equal(nameof(OpponentMode.Computer), document.RootElement.GetProperty("opponent").GetString());
        Assert.False(document.RootElement.TryGetProperty("opponentType", out _), json);
    }

    // --- Binding: a client-supplied opponentType binds nothing onto the DTO --------------------

    [Fact]
    public void Deserialize_BodyContainingOpponent_StillBindsTheSupportedMember()
    {
        // Control case for the two ignore assertions below: the one supported member keeps
        // binding, so a failure there means "opponentType specifically was bound", not "nothing
        // binds anymore".
        var request = JsonSerializer.Deserialize<CreateGameRequest>(
            """{"opponent":"Computer"}""",
            HostJsonOptions);

        Assert.NotNull(request);
        Assert.Equal(OpponentMode.Computer, request!.Opponent);
    }

    [Fact]
    public void Deserialize_BodyContainingOnlyOpponentType_BindsNothingOntoTheDto()
    {
        // A body whose only property is the response-only field name binds no member: the
        // unmatched JSON property is skipped by the shared serializer settings, and the DTO
        // keeps its Human default rather than adopting the client's value.
        var request = JsonSerializer.Deserialize<CreateGameRequest>(
            """{"opponentType":"Computer"}""",
            HostJsonOptions);

        Assert.NotNull(request);
        Assert.Equal(OpponentMode.Human, request!.Opponent);
    }

    [Fact]
    public void Deserialize_BodyContainingBothOpponentAndOpponentType_BindsOnlyOpponent()
    {
        // Even when both names are present, only "opponent" is consulted: the DTO's Opponent
        // follows the supported member ("Human"), and the client's "opponentType":"Computer"
        // contributes nothing.
        var request = JsonSerializer.Deserialize<CreateGameRequest>(
            """{"opponent":"Human","opponentType":"Computer"}""",
            HostJsonOptions);

        Assert.NotNull(request);
        Assert.Equal(OpponentMode.Human, request!.Opponent);
    }

    // --- End to end: the response's opponentType comes from the server, never the request ------

    [Fact]
    public async Task CreateGame_BodyWithOnlyOpponentType_DoesNotInfluenceTheResponseOpponentType()
    {
        using var factory = new FakeGameServiceApiFactory();

        var (rawJson, gameState) = await CreateGameAsync(factory, """{"opponentType":"Computer"}""");

        // The body property bound nothing, so the controller handed the service the Human
        // default — the client's "Computer" never reached the domain.
        var serviceArgument = Assert.Single(factory.GameService.CreateGameCalls);
        Assert.Equal(OpponentMode.Human, serviceArgument);

        // The response's opponentType is read back from the opponent the service stored
        // (Human), so the client-supplied value neither appears nor influences it.
        Assert.True(gameState.TryGetProperty("opponentType", out var opponentType), rawJson);
        Assert.Equal(nameof(OpponentMode.Human), opponentType.GetString());
        Assert.NotEqual("Computer", opponentType.GetString());
    }

    [Fact]
    public async Task CreateGame_BodyWhereOpponentTypeContradictsOpponent_ResponseFollowsTheServerNormalizedOpponent()
    {
        // The discriminating direction: the client asks for a computer opponent through the
        // supported "opponent" member while simultaneously sending a contradicting
        // "opponentType":"Human". An implementation that echoed the body's opponentType would
        // answer "Human" here; the contract requires the answer to come from the server-stored
        // discriminator, which is Computer.
        using var factory = new FakeGameServiceApiFactory();

        var (rawJson, gameState) = await CreateGameAsync(
            factory,
            """{"opponent":"Computer","opponentType":"Human"}""");

        var serviceArgument = Assert.Single(factory.GameService.CreateGameCalls);
        Assert.Equal(OpponentMode.Computer, serviceArgument);

        Assert.True(gameState.TryGetProperty("opponentType", out var opponentType), rawJson);
        Assert.Equal(nameof(OpponentMode.Computer), opponentType.GetString());
        Assert.NotEqual("Human", opponentType.GetString());
    }

    [Fact]
    public async Task CreateGame_BodyWithOutOfVocabularyOpponentType_IsSkippedNotBoundOrRejected()
    {
        // A value no OpponentMode member could ever produce: were the property actually bound
        // through the shared JsonStringEnumConverter, "Spectator" would fail model binding and
        // the request would come back 400. It must instead be skipped entirely — a 201 whose
        // opponentType is the server's Human default, never the client's string.
        using var factory = new FakeGameServiceApiFactory();

        var (rawJson, gameState) = await CreateGameAsync(factory, """{"opponentType":"Spectator"}""");

        var serviceArgument = Assert.Single(factory.GameService.CreateGameCalls);
        Assert.Equal(OpponentMode.Human, serviceArgument);

        Assert.True(gameState.TryGetProperty("opponentType", out var opponentType), rawJson);
        Assert.Equal(nameof(OpponentMode.Human), opponentType.GetString());
        Assert.NotEqual("Spectator", opponentType.GetString());
    }

    /// <summary>
    /// Posts a raw, client-controlled JSON body to <c>POST /api/games</c> and returns the raw
    /// response body together with its parsed <c>gameState</c> member. Raw strings on both
    /// sides are deliberate: the point of these tests is what the API does with the property
    /// names and values the client actually put on the wire, without any typed client model
    /// silently re-shaping either direction.
    /// </summary>
    private static async Task<(string RawJson, JsonElement GameState)> CreateGameAsync(
        FakeGameServiceApiFactory factory,
        string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await factory.CreateClient().PostAsync("/api/games", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var rawJson = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(rawJson);

        Assert.True(document.RootElement.TryGetProperty("gameState", out var gameState), rawJson);

        // Clone detaches the element from the document disposed above so callers can keep
        // asserting against it.
        return (rawJson, gameState.Clone());
    }

    /// <summary>
    /// Boots the real API host — real routing, real MVC JSON model binding with the exact
    /// <see cref="JsonStringEnumConverter"/> Program.cs registers, the real create-game action
    /// and the real <see cref="GameStateResponse.FromGame"/> mapping — but swaps
    /// <see cref="IGameService"/> for a recording in-memory fake. Nothing on that path touches
    /// a database, so unlike the <see cref="ChessApiCollection"/> tests this needs no SQL
    /// Server container.
    /// </summary>
    private sealed class FakeGameServiceApiFactory : WebApplicationFactory<Program>
    {
        public RecordingGameService GameService { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Any non-Development environment keeps Program's startup migration pass (and the
            // OpenAPI mapping) out of the boot, so the host comes up with no database at all.
            builder.UseEnvironment("UnitTests");

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGameService>();
                services.AddSingleton<IGameService>(GameService);
            });
        }
    }

    /// <summary>
    /// In-memory <see cref="IGameService"/> double that records every opponent mode the
    /// controller asks it to create a game with, and stores exactly that mode on the returned
    /// game — mirroring what the real GameService.CreateGameAsync persists — so the tests can
    /// assert both what the request bound and what the response then read back.
    /// </summary>
    private sealed class RecordingGameService : IGameService
    {
        public List<OpponentMode> CreateGameCalls { get; } = [];

        public Task<Game> CreateGameAsync(OpponentMode opponentMode = OpponentMode.Human)
        {
            CreateGameCalls.Add(opponentMode);

            var game = new Game
            {
                Id = Guid.NewGuid(),
                WhiteSlotToken = Guid.NewGuid(),
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            };

            // The same normalization the real service performs: Computer is stored as Computer
            // (seating the AI on Black immediately); anything else keeps the entity's Human
            // default. The response's opponentType is read back from this stored value, which
            // is the server-normalized opponent these tests pin.
            if (opponentMode == OpponentMode.Computer)
            {
                game.OpponentMode = OpponentMode.Computer;
                game.BlackSlotToken = Guid.NewGuid();
                game.Status = GameStatus.Active;
            }

            return Task.FromResult(game);
        }

        public Task<Game> JoinGameAsync(Guid gameId) => throw new NotSupportedException();

        public Task<Game> GetGameAsync(Guid gameId) => throw new NotSupportedException();

        public Task<Game> SubmitMoveAsync(
            Guid gameId,
            Guid slotToken,
            string fromSquare,
            string toSquare,
            PromotionPieceType? promotion) => throw new NotSupportedException();

        public Task<IReadOnlyList<Move>> GetMoveHistoryAsync(Guid gameId) =>
            throw new NotSupportedException();
    }
}
