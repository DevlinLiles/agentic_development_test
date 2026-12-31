using System.Text.Json.Serialization;
using ChessMvp.Api.Hubs;
using ChessMvp.Api.Infrastructure;
using ChessMvp.Domain.Abstractions;
using ChessMvp.Domain.Services;
using ChessMvp.Infrastructure;
using ChessMvp.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

const string ClientCorsPolicy = "ClientOrigin";

// Add services to the container.

builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// --- Composition root -------------------------------------------------------
// AddChessInfrastructure registers everything the persistence and rules layers contribute:
//   ChessDbContext (scoped, per-request DbContext lifetime via AddDbContext),
//   IGameRepository -> GameRepository (scoped: it holds a scoped ChessDbContext, so it must
//                      never outlive the request it serves),
//   IChessRulesEngine -> GerasimleoChessRulesEngineAdapter (singleton: stateless adapter),
//   IChessAi -> HeuristicChessAi (scoped, per ADR-0084, so it shares the request scope with
//               the services below).
// The repository registration therefore lives here only by delegation; that is intentional —
// the infrastructure project owns its own wiring so the tests can pin it independently.
builder.Services.AddChessInfrastructure(builder.Configuration);

// The single use-case facade GamesController (and GameHub) depend on. Scoped to match the
// repository it consumes from the same request scope. The notifier and AI are optional
// constructor arguments, so both are supplied here to enable live updates and the computer
// opponent; they resolve from the same scope as the repository per the DI contract tests.
builder.Services.AddScoped<IGameService, GameService>();
builder.Services.AddSingleton<IGameNotifier, SignalRGameNotifier>();

// Translates domain exceptions that escape a controller into their HTTP equivalents — most
// importantly the conflict family (GameNotActive, GameStateConflict) to 409. Registered
// singleton: the handler is stateless. AddProblemDetails is required to back
// UseExceptionHandler, and also covers anything the handler declines (returns false).
builder.Services.AddSingleton<DomainExceptionHandler>();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddProblemDetails();
// ---------------------------------------------------------------------------

// Without this, SignalR's JSON hub protocol serializes enums as their underlying int, while the
// REST controllers (configured above) serialize them as strings — the two transports would
// disagree on wire format for the same GameStateResponse payload.
builder.Services.AddSignalR()
    .AddJsonProtocol(options =>
        options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// SignalR requires a specific allowed origin (not AllowAnyOrigin) whenever AllowCredentials is
// used, so the client origin is read from config rather than wildcarded.
var clientOrigin = builder.Configuration["Cors:ClientOrigin"];
builder.Services.AddCors(options =>
{
    options.AddPolicy(ClientCorsPolicy, policy =>
    {
        if (!string.IsNullOrWhiteSpace(clientOrigin))
        {
            policy.WithOrigins(clientOrigin)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Must run first in the pipeline so an exception thrown anywhere downstream (controller action,
// filter, SignalR hub) is caught and mapped rather than surfacing as a bare 500.
app.UseExceptionHandler();

// Pending EF Core migrations (currently AddOpponentModeToGame) are applied automatically at
// startup, so bringing the stack up never needs a manual `dotnet ef database update` step.
// This is scoped to the local Development environment only: any other environment is expected
// to control schema changes through its own release process.
ApplyPendingMigrations(app);

// This is a local-only MVP with no HTTPS/production requirement yet (see product spec):
// redirecting to HTTPS in Development just forces every client onto the untrusted local dev
// cert for no benefit, breaking plain-HTTP usage from both real browsers and test tooling
// unless `dotnet dev-certs https --trust` has been run. Skip it outside Development.
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors(ClientCorsPolicy);

app.UseAuthorization();

app.MapControllers();
app.MapHub<GameHub>("/hubs/game");

app.Run();

// Applies pending EF Core migrations at startup, retrying the transient failures that occur
// while the SQL Server container is still coming up (server not reachable yet, login or
// database not provisioned, connection cut mid-flight). Non-transient failures are never
// retried, and once the retry budget is spent the last exception propagates and crashes
// startup: a database that stays unavailable must fail loudly, not be silently ignored.
static void ApplyPendingMigrations(WebApplication app)
{
    if (!app.Environment.IsDevelopment())
    {
        return;
    }

    var logger = app.Services.GetRequiredService<ILogger<Program>>();

    const int MaxAttempts = 6;
    const int BaseDelaySeconds = 2;
    const int MaxDelaySeconds = 30;

    for (var attempt = 1; ; attempt++)
    {
        // A fresh scope per attempt: a DbContext whose connection just failed cannot be
        // reused safely, and each EF migration already applies in its own transaction.
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChessDbContext>();

        try
        {
            db.Database.Migrate();
            logger.LogInformation(
                "Database migrations applied on attempt {Attempt}/{MaxAttempts}.",
                attempt,
                MaxAttempts);
            return;
        }
        catch (Exception ex) when (attempt < MaxAttempts && IsTransientDatabaseFailure(ex))
        {
            var delaySeconds = Math.Min(BaseDelaySeconds * (1 << (attempt - 1)), MaxDelaySeconds);
            logger.LogWarning(
                ex,
                "Applying database migrations failed on attempt {Attempt}/{MaxAttempts}; retrying in {DelaySeconds}s.",
                attempt,
                MaxAttempts,
                delaySeconds);

            Thread.Sleep(TimeSpan.FromSeconds(delaySeconds));
        }
    }
}

// Transient conditions heal on their own while the database container finishes starting up or
// a moment of throttling passes. Everything else — a migration whose SQL cannot apply, a bad
// connection string, missing permissions — would fail identically on every retry, so it is
// surfaced immediately instead of burning the retry budget.
static bool IsTransientDatabaseFailure(Exception exception)
{
    int[] transientSqlErrorNumbers =
    [
        -2, // Timeout: the server did not answer before the client gave up.
        2, 53, 64, 20, 121, 233, // Server/instance not reachable yet, transport-level failures.
        1205, // Chosen as deadlock victim.
        4060, 18456, // Database/login not ready while the SQL Server container initialises.
        40197, 40501, 40613, 10928, 10929, // Throttling, resource limits, database unavailable.
        10053, 10054, 10060, 10061 // TCP connect, reset and timeout failures.
    ];

    return exception is SqlException sql
        && Array.Exists(transientSqlErrorNumbers, number => number == sql.Number);
}

// Exposes the implicit Program class to WebApplicationFactory<Program> in the integration tests.
public partial class Program;
