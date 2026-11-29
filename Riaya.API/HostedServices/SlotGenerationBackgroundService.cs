using Riaya.Infrastructure.Services.TimeSlots;
using Riaya.Persistence.Context;

namespace Riaya.API.HostedServices;

/// <summary>
/// Runs slot generation once on startup and then every six hours.
/// </summary>
public class SlotGenerationBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SlotGenerationBackgroundService> _logger;

    public SlotGenerationBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<SlotGenerationBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var created = await SlotGenerator.GenerateAsync(context, stoppingToken);
                _logger.LogInformation("Slot generation created {Count} slots", created);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Slot generation failed");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
