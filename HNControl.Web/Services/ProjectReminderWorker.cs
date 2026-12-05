namespace HNControl.Web.Services;

public sealed class ProjectReminderWorker(IServiceScopeFactory scopes, ILogger<ProjectReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ProjectReminderService>();
                await service.RunAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "No se pudo ejecutar el ciclo de recordatorios de proyectos.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
