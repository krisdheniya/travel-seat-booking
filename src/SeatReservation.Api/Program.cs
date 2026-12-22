using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Data;

var migrateAndSeed = args is ["--migrate-and-seed"];
var builder = WebApplication.CreateBuilder(migrateAndSeed ? [] : args);
builder.Services.AddControllers();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContextFactory<ReservationDbContext>((services, options) =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Configure the Postgres connection string.");
    options.UseNpgsql(connectionString);
});

await using var app = builder.Build();
if (migrateAndSeed)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ReservationDbContext>();
    using var shutdown = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        shutdown.Cancel();
    };

    Console.CancelKeyPress += cancel;
    try
    {
        await db.Database.MigrateAsync(shutdown.Token);
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        await DemoSeed.RunAsync(db, clock.GetUtcNow(), shutdown.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancel;
    }

    return;
}

app.MapControllers();
app.MapHealthChecks("/health");
await app.RunAsync();

public partial class Program;
