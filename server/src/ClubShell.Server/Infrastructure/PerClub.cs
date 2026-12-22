using System.Diagnostics;

namespace ClubShell.Server.Infrastructure;

/// <summary>
/// One club never holds up or stops the others in a worker's pass (D-137, D-138): each club's failure is logged and stays its own, and slow
/// outbound work (webhooks, trailers) goes club by club side by side, in order within a club.
/// </summary>
public static class PerClub
{
    /// <summary>The clubs one after another; one that fails is logged and left to the next pass.</summary>
    public static async Task ForEachAsync(IEnumerable<Guid> clubs, Func<Guid, Task> handle, ILogger logger, string what)
    {
        foreach (var clubId in clubs)
        {
            try
            {
                await handle(clubId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "{What} failed for club {ClubId}", what, clubId);
            }
        }
    }

    /// <summary>
    /// The queue rows of at most <paramref name="parallel"/> clubs at a time. A club that has worked for
    /// <paramref name="budget"/> leaves its other rows to the next pass, so a pass is not longer than that and one row. A row
    /// that fails is logged, and the club goes on with the next one. Returns the rows handled.
    /// </summary>
    public static async Task<int> DrainAsync<T>(
        IEnumerable<T> rows, Func<T, Guid> clubOf, int parallel, TimeSpan budget, Func<T, CancellationToken, Task> handle, ILogger logger, string what,
        CancellationToken cancellationToken)
    {
        var handled = 0;
        await Parallel.ForEachAsync(
            rows.GroupBy(clubOf),
            new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
            async (club, token) =>
            {
                var started = Stopwatch.GetTimestamp();
                foreach (var row in club)
                {
                    if (Stopwatch.GetElapsedTime(started) >= budget)
                    {
                        return;
                    }

                    try
                    {
                        await handle(row, token);
                        Interlocked.Increment(ref handled);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "{What} failed for club {ClubId}", what, club.Key);
                    }
                }
            });
        return handled;
    }
}
