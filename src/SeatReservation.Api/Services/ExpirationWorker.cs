using Microsoft.Extensions.Options;

namespace SeatReservation.Api.Services;

internal sealed class ExpirationWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<ExpirationOptions> options,
    ILogger<ExpirationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.IntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var expiration = scope.ServiceProvider.GetRequiredService<ExpirationService>();
                    var count = await expiration.ExpireBatchAsync(settings.BatchSize, stoppingToken);
                    if (count > 0)
                    {
                        logger.LogInformation("Expired {ReservationCount} held reservations", count);
                    }
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    logger.LogError(error, "Reservation expiration batch failed. Retrying on the next interval.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
