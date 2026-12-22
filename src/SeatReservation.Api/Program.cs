using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Data;
using SeatReservation.Api.Infrastructure;
using SeatReservation.Api.Services;

var migrateAndSeed = args is ["--migrate-and-seed"];
var builder = WebApplication.CreateBuilder(migrateAndSeed ? [] : args);
builder.Services.AddControllers();
builder.Services.AddHealthChecks();
builder.Services.AddProblemDetails();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<TripService>();
builder.Services.AddSingleton<TripCache>();
builder.Services.AddScoped<ExpirationService>();
builder.Services.AddHostedService<ExpirationWorker>();
builder.Services.AddOptions<ReservationOptions>().BindConfiguration("Reservations")
    .Validate(options => options.HoldTtlSeconds > 0, "Hold TTL must be positive.")
    .ValidateOnStart();
builder.Services.AddOptions<ExpirationOptions>().BindConfiguration("Expiration")
    .Validate(options => options.IntervalSeconds is > 0 and <= 4_294_967, "Expiration interval exceeds timer limits.")
    .Validate(options => options.BatchSize > 0, "Expiration batch size must be positive.")
    .ValidateOnStart();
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

app.UseExceptionHandler();
app.UseStatusCodePages();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();
app.MapHealthChecks("/health");
await app.RunAsync();

public partial class Program;
