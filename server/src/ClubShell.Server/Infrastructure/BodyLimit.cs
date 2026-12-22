using Microsoft.AspNetCore.Http.Features;

namespace ClubShell.Server.Infrastructure;

/// <summary>
/// The largest request body (D-139): <see cref="Default"/> for every route instead of Kestrel's 30 MB, since a body may be read before
/// the caller is known (a signature covers it); a route that takes files raises it with <see cref="Allow"/> once it knows the caller.
/// </summary>
public static class BodyLimit
{
    /// <summary>JSON only: the largest, a telemetry batch (120 samples, 100 events) or the club's settings, is well under 1 MB.</summary>
    public const long Default = 4 * 1024 * 1024;

    /// <summary>
    /// Up to <paramref name="bytes"/> for this request, and some more: of a chunked body Kestrel counts the chunk headers too, so
    /// the route counts the exact size itself.
    /// </summary>
    public static void Allow(HttpContext context, long bytes)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = bytes + (bytes / 8) + 1024;
        }
    }
}
