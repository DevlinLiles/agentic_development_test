using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Services;
using ChessMvp.Infrastructure;
using ChessMvp.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChessMvp.Domain.Tests;

/// <summary>
/// Composition facts for the <see cref="AddChessInfrastructure"/> registration: what the root
/// wires up is what the rest of the application must be able to rely on, so these tests build a
/// real <see cref="ServiceProvider"/> from the production extension method — no substitute
/// registrations, no hand-built instances — and ask it the three questions that ADR-0084 answers
/// for the AI seam.
/// <para>
/// ADR-0084 lifetime-matches <see cref="IChessAi"/> to its scoped consumer, i.e. to
/// <see cref="IGameRepository"/>: one AI instance shared with everything resolved alongside it in
/// the same scope, and a fresh instance for every new scope. A singleton registration would hand
/// every scope the same instance; a transient one would hand the same scope two instances —
/// either drift away from the repository the AI is composed with and is caught below.
/// </para>
/// <para>
/// The connection string handed to the configuration is a placeholder: building the container
/// only records the <see cref="ChessDbContext"/> options, it never opens a connection, and the
/// facts below ask the container for the AI seam, the repository seam and the service descriptors
/// rather than for a database round-trip.
/// </para>
/// </summary>
public class DependencyIntegrationTests
{
    /// <summary>
    /// Builds the container exactly as the application root does, minus the hosting pieces these
    /// facts do not exercise.
    /// </summary>
    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ChessMvpDb"] = "Server=localhost;Database=ChessMvp;TrustServerCertificate=true",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddChessInfrastructure(configuration);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddChessInfrastructure_ResolvesIChessAiAsHeuristicChessAi()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        var resolved = scope.ServiceProvider.GetService<IChessAi>();

        // The heuristic is the composed implementation behind the seam: consumers depend on
        // IChessAi and the container must answer with exactly this concrete type.
        Assert.NotNull(resolved);
        Assert.IsType<HeuristicChessAi>(resolved);
    }

    [Fact]
    public void AddChessInfrastructure_RegistersIChessAiScopedMatchingIGameRepository()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ChessMvpDb"] = "Server=localhost;Database=ChessMvp;TrustServerCertificate=true",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddChessInfrastructure(configuration);

        var chessAiDescriptor = services.Single(d => d.ServiceType == typeof(IChessAi));
        var gameRepositoryDescriptor = services.Single(d => d.ServiceType == typeof(IGameRepository));

        // ADR-0084: the AI lives exactly as long as the repository it is composed with. Stating
        // the expected lifetime outright keeps the pairing from drifting to singleton or
        // transient, and the comparison pins the two descriptors to each other.
        Assert.Equal(ServiceLifetime.Scoped, chessAiDescriptor.Lifetime);
        Assert.Equal(gameRepositoryDescriptor.Lifetime, chessAiDescriptor.Lifetime);

        // Implementation type named on the descriptor, so the mapping is visible in the
        // registration itself rather than only through what resolution happens to answer.
        Assert.Equal(typeof(HeuristicChessAi), chessAiDescriptor.ImplementationType);

        // The two scoped seams must actually resolve together out of one scope: a container that
        // cannot serve the pair in the same unit of work would make the lifetime match moot.
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var chessAi = scope.ServiceProvider.GetRequiredService<IChessAi>();
        var gameRepository = scope.ServiceProvider.GetRequiredService<IGameRepository>();

        Assert.IsType<HeuristicChessAi>(chessAi);
        Assert.IsType<GameRepository>(gameRepository);
    }

    [Fact]
    public void AddChessInfrastructure_ScopedIChessAiSharesOneInstancePerScope()
    {
        using var provider = BuildProvider();

        using (var scope = provider.CreateScope())
        {
            var first = scope.ServiceProvider.GetRequiredService<IChessAi>();
            var second = scope.ServiceProvider.GetRequiredService<IChessAi>();

            // Scoped: everything resolved alongside the AI in one scope sees the same instance,
            // which is the per-request sharing ADR-0084 asks for.
            Assert.Same(first, second);
        }

        using (var firstScope = provider.CreateScope())
        using (var secondScope = provider.CreateScope())
        {
            var fromFirstScope = firstScope.ServiceProvider.GetRequiredService<IChessAi>();
            var fromSecondScope = secondScope.ServiceProvider.GetRequiredService<IChessAi>();

            // ...and every new scope gets its own, so no state can leak across requests. This is
            // the half a singleton registration would fail.
            Assert.NotSame(fromFirstScope, fromSecondScope);
        }
    }
}
