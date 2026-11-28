using CareerConnect.Infrastructure.Persistence;

namespace CareerConnect.Api.Services;

// Runs once when the API starts, then every six hours while the API runs.
// Disable with DemoJobs:AutoRenew or change the interval/cutoff here and in DemoJobRenewal.
public sealed class DemoJobRenewalWorker(IServiceScopeFactory scopes, ILogger<DemoJobRenewalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var renewed = await DemoJobRenewal.RenewAsync(db, DateTime.UtcNow, stoppingToken);
                if (renewed > 0) logger.LogInformation("Renewed {Count} demo job postings.", renewed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not renew demo job postings. Will retry on the next scheduled check.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
