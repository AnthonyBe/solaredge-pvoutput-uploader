using SolarEdgeUploader.Core.Updates;

namespace SolarEdgeUploader.Service;

/// <summary>Checks for a new version at start-up and once a day, separately from the uploads so it can never hold them up.</summary>
public sealed class UpdateCheckWorker(AppServices app, ILogger<UpdateCheckWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await app.Updates.CheckAsync(stoppingToken);
                await Task.Delay(UpdateChecker.Interval, app.Time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // An exception here would stop the whole service, which a version check never justifies.
                logger.LogInformation("The check for a new version stopped until the service restarts: {Message}", e.Message);
                return;
            }
        }
    }
}
