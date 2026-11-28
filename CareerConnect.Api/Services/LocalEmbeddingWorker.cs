using CareerConnect.Infrastructure.Persistence;

namespace CareerConnect.Api.Services;

/// <summary>Reindexes existing records in bounded batches after a model update.</summary>
public sealed class LocalEmbeddingWorker(IServiceScopeFactory scopes, ILogger<LocalEmbeddingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                using var window = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                window.CancelAfter(TimeSpan.FromMinutes(3));
                while (!window.IsCancellationRequested)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var (jobs, profiles) = await LocalEmbeddingRefresh.RunBatchAsync(db, window.Token);
                    if (jobs + profiles == 0) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogWarning("Local vector refresh will retry ({ErrorType}).", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
