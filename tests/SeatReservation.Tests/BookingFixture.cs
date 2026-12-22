using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SeatReservation.Api.Data;
using SeatReservation.Api.Domain;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

namespace SeatReservation.Tests;

[CollectionDefinition(Name)]
public sealed class BookingIntegrationCollection : ICollectionFixture<BookingFixture>
{
    public const string Name = "Booking integration";
}

public sealed class BookingFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly RedisContainer redis = new RedisBuilder("redis:7-alpine").Build();

    internal string RedisConnection => redis.GetConnectionString();

    public Task InitializeAsync() => Task.WhenAll(postgres.StartAsync(), redis.StartAsync());

    public Task DisposeAsync() => Task.WhenAll(postgres.DisposeAsync().AsTask(), redis.DisposeAsync().AsTask());

    internal async Task<BookingHost> CreateHostAsync(
        bool workerEnabled = false, int batchSize = 100, TimeSpan? departureIn = null,
        string? redisConnection = null, IInterceptor? interceptor = null)
    {
        var database = $"booking_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(postgres.GetConnectionString()))
        {
            await connection.OpenAsync();
            // The database name consists only of a fixed prefix and generated hexadecimal characters.
            await using var command = new NpgsqlCommand($"CREATE DATABASE {database}", connection);
            await command.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Database = database
        }.ConnectionString;
        var clock = new TestClock(new DateTimeOffset(2030, 1, 7, 23, 58, 0, TimeSpan.Zero));
        var trip = new Trip
        {
            Id = Guid.NewGuid(), Origin = $"North-{Guid.NewGuid():N}", Destination = "South",
            DepartureAt = clock.GetUtcNow() + (departureIn ?? TimeSpan.FromDays(1))
        };
        var otherTrip = new Trip
        {
            Id = Guid.NewGuid(), Origin = "East", Destination = "West", DepartureAt = trip.DepartureAt.AddMinutes(5)
        };
        var seats = Enumerable.Range(1, 30).Select(number => new Seat
        {
            Id = Guid.NewGuid(), TripId = trip.Id, SeatNumber = number
        }).ToArray();

        await using (var db = BookingHost.OpenDatabase(connectionString))
        {
            await db.Database.MigrateAsync();
            db.Trips.AddRange(trip, otherTrip);
            db.Seats.AddRange(seats);
            await db.SaveChangesAsync();
        }

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            ["ConnectionStrings:Redis"] = redisConnection,
            ["Expiration:Enabled"] = workerEnabled.ToString(),
            ["Expiration:IntervalSeconds"] = "1",
            ["Expiration:BatchSize"] = batchSize.ToString(CultureInfo.InvariantCulture)
        };
        return new BookingHost(settings, clock, trip, otherTrip, seats, interceptor);
    }
}

internal sealed class BookingHost : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> settings;
    private readonly IInterceptor? interceptor;

    public BookingHost(Dictionary<string, string?> settings, TestClock clock, Trip trip, Trip otherTrip,
        Seat[] seats, IInterceptor? interceptor)
    {
        this.settings = settings;
        this.interceptor = interceptor;
        Clock = clock;
        Trip = trip;
        OtherTrip = otherTrip;
        Seats = seats;
        Client = CreateClient(new() { AllowAutoRedirect = false });
        Client.Timeout = TimeSpan.FromSeconds(20);
    }

    public TestClock Clock { get; }
    public Trip Trip { get; }
    public Trip OtherTrip { get; }
    public Seat[] Seats { get; }
    public HttpClient Client { get; }

    public ReservationDbContext OpenDatabase() => OpenDatabase(settings["ConnectionStrings:Postgres"]!);

    public static ReservationDbContext OpenDatabase(string connectionString) => new(
        new DbContextOptionsBuilder<ReservationDbContext>().UseNpgsql(connectionString).Options);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            if (interceptor is not null)
            {
                services.AddDbContextFactory<ReservationDbContext>(options => options.AddInterceptors(interceptor));
            }
        });
    }
}

internal sealed class TestClock(DateTimeOffset initialTime) : TimeProvider
{
    private long utcTicks = initialTime.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan interval) => Interlocked.Add(ref utcTicks, interval.Ticks);
}
