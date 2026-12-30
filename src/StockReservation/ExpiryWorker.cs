namespace StockReservation;

/// <summary>Returns the stock of overdue reservations once a second.</summary>
public sealed class ExpiryWorker(ReservationService reservations, ILogger<ExpiryWorker> logger) : BackgroundService
{
    private const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                int expired;
                do
                {
                    expired = await reservations.ExpireDueAsync(BatchSize, stoppingToken);
                    if (expired > 0)
                        logger.LogInformation("Expired {Count} reservations", expired);
                }
                while (expired == BatchSize);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Expiry sweep failed; trying again on the next tick");
            }
        }
    }
}
