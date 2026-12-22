using System.Security.Cryptography;
using System.Text.Json;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Services;
using StackExchange.Redis;

namespace SeatReservation.Api.Infrastructure;

public sealed class TripCache : IAsyncDisposable
{
    private const int TimeoutMilliseconds = 500;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(TimeoutMilliseconds);
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private readonly ILogger<TripCache> logger;
    private readonly Lazy<Task<ConnectionMultiplexer>>? connection;

    public TripCache(IConfiguration configuration, ILogger<TripCache> logger)
    {
        this.logger = logger;
        var connectionString = configuration.GetConnectionString("Redis");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            connection = new(() => ConnectAsync(connectionString));
        }
    }

    internal async Task<TripResponse[]> GetOrLoadAsync(
        TripSearch search, Func<CancellationToken, Task<TripResponse[]>> load, CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            return await load(cancellationToken);
        }

        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(search)));
        var key = $"seat-reservation:trips:v1:{hash}";
        IDatabase? database = null;
        try
        {
            var multiplexer = await connection.Value.WaitAsync(Timeout, cancellationToken);
            database = multiplexer.GetDatabase();
            var value = await database.StringGetAsync(key).WaitAsync(Timeout, cancellationToken);
            if (value.HasValue && JsonSerializer.Deserialize<TripResponse[]>(value.ToString()) is { } cached)
            {
                logger.LogInformation("Trip search cache hit for {CacheKey}", key);
                return cached;
            }

            logger.LogInformation("Trip search cache miss for {CacheKey}", key);
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            logger.LogWarning(error, "Trip search cache read failed. Querying PostgreSQL.");
            database = null;
        }

        var trips = await load(cancellationToken);
        if (database is not null)
        {
            try
            {
                await database.StringSetAsync(key, JsonSerializer.SerializeToUtf8Bytes(trips), Ttl)
                    .WaitAsync(Timeout, cancellationToken);
            }
            catch (Exception error) when (IsCacheFailure(error))
            {
                logger.LogWarning(error, "Trip search cache write failed.");
            }
        }

        return trips;
    }

    public async ValueTask DisposeAsync()
    {
        if (connection?.IsValueCreated == true)
        {
            try
            {
                var multiplexer = await connection.Value;
                await multiplexer.DisposeAsync();
            }
            catch (Exception error) when (IsCacheFailure(error))
            {
                logger.LogDebug(error, "Redis connection could not be closed.");
            }
        }
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectRetry = 0;
        options.ConnectTimeout = TimeoutMilliseconds;
        options.AsyncTimeout = TimeoutMilliseconds;
        options.BacklogPolicy = BacklogPolicy.FailFast;
        return await ConnectionMultiplexer.ConnectAsync(options);
    }

    private static bool IsCacheFailure(Exception error) =>
        error is RedisException or TimeoutException or ArgumentException or JsonException;
}
