using FlashSale.Lambda.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlashSale.Api.Services;

public sealed class ExpirationBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ExpirationBackgroundService> _logger;

    public ExpirationBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<ExpirationBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<TransactionalReservationService>();
                var expired = await processor.ExpireStaleReservationsAsync(ct: stoppingToken);
                if (expired > 0)
                {
                    _logger.LogInformation("Expired {Count} stale reservations and released stock.", expired);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to run expiration sweep.");
            }
        }
    }
}
