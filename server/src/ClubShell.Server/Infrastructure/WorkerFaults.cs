namespace ClubShell.Server.Infrastructure;

/// <summary>
/// An exception out of a <see cref="BackgroundService"/> stops the host, yet <c>app.Run()</c> returns normally and the process
/// exits with 0, which a restart policy "on failure" takes for a planned stop (D-135).
/// </summary>
public static class WorkerFaults
{
    public static bool Any(IEnumerable<IHostedService> services) =>
        services.OfType<BackgroundService>().Any(w => w.ExecuteTask is { IsFaulted: true });
}
