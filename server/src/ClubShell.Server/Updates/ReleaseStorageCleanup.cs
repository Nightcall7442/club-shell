using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Updates;

/// <summary>
/// D-122: the release folders of <c>Updates:StoragePath</c> (<c>&lt;channel&gt;/&lt;version&gt;/</c>) are pruned to the
/// newest <c>Updates:KeepReleases</c> (3) versions up to each channel's current release. Never deleted: the channel's current
/// release and anything newer (a publisher uploads the packages before it posts the manifest), a version any PC of any club
/// reports running (Agent or Shell), a folder any channel's current manifest points into, a folder written in the last day,
/// and anything that is not a version folder or is a link. Partial imports (<c>*.part</c>) older than a day go too. Only the
/// release table's one row per channel exists in the database: there are no update rows to prune. Run by the maintenance
/// pass (<see cref="Infrastructure.MaintenanceWorker"/>, under its lock) at most once an hour.
/// </summary>
public sealed partial class ReleaseStorageCleanup(NpgsqlDataSource db, UpdateOptions options, Releases releases, TimeProvider clock, ILogger<ReleaseStorageCleanup> logger)
{
    /// <summary>A folder or partial file younger than this is left alone.</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromDays(1);

    /// <summary>A version folder of a channel: its name and when it was last written.</summary>
    public sealed record VersionFolder(string Version, DateTimeOffset Written);

    /// <summary>
    /// The folders to delete: of the versions up to <paramref name="current"/>, all but the newest <paramref name="keep"/>
    /// (the current one counts), except those in use or younger than <see cref="MinAge"/>. Nothing without a current release.
    /// </summary>
    public static IReadOnlyList<string> Plan(IReadOnlyList<VersionFolder> folders, string? current, int keep, IReadOnlySet<string> inUse, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(inUse);
        if (Releases.Parse(current) is null)
        {
            return [];
        }

        var older = folders
            .Where(f => Releases.Parse(f.Version) is not null && Releases.Compare(f.Version, current) <= 0)
            .OrderByDescending(f => f.Version, Comparer<string>.Create(Releases.Compare))
            .ToList();
        return
        [
            .. older.Skip(Math.Max(1, keep))
                .Where(f => !string.Equals(f.Version, current, StringComparison.Ordinal) && !inUse.Contains(f.Version) && now - f.Written >= MinAge)
                .Select(f => f.Version),
        ];
    }

    /// <summary>One pass over every channel; the folders deleted. Never throws for the file system.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var root = options.StoragePath;
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var inUse = await InUseAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var deleted = 0;
        foreach (var channel in Releases.Channels)
        {
            var channelDir = Path.Combine(root, channel);
            if (!Directory.Exists(channelDir) || IsLink(channelDir))
            {
                continue;
            }

            var current = (await releases.LatestAsync(channel))?.Version;
            var folders = new List<VersionFolder>();
            foreach (var dir in new DirectoryInfo(channelDir).EnumerateDirectories())
            {
                if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && dir.LinkTarget is null && VersionName().IsMatch(dir.Name))
                {
                    folders.Add(new VersionFolder(dir.Name, Newest(dir)));
                    deleted += DeleteStalePartials(dir, now);
                }
            }

            foreach (var version in Plan(folders, current, options.KeepReleases, inUse, now))
            {
                if (DeleteTree(new DirectoryInfo(Path.Combine(channelDir, version))))
                {
                    deleted++;
                    logger.LogInformation("Release {Channel}/{Version} removed from the update storage (keeping {Keep} up to {Current})", channel, version, options.KeepReleases, current);
                }
            }
        }

        return deleted;
    }

    /// <summary>Versions the PCs report running and the folders the current manifests point into.</summary>
    private async Task<HashSet<string>> InUseAsync(CancellationToken cancellationToken)
    {
        await using var c = await db.OpenConnectionAsync(cancellationToken);
        var versions = (await c.QueryAsync<string>(new CommandDefinition(
            "SELECT agent_version FROM pcs WHERE agent_version <> '' UNION SELECT shell_version FROM pcs WHERE shell_version <> ''",
            cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        var manifests = await c.QueryAsync<string>(new CommandDefinition("SELECT manifest::text FROM update_releases", cancellationToken: cancellationToken));
        foreach (var manifest in manifests)
        {
            using var doc = JsonDocument.Parse(manifest);
            if (doc.RootElement.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object)
            {
                foreach (var component in components.EnumerateObject())
                {
                    if (component.Value.ValueKind == JsonValueKind.Object && component.Value.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                        && UrlFolder().Match(url.GetString()!) is { Success: true } m)
                    {
                        versions.Add(m.Groups[1].Value);
                    }
                }
            }
        }

        return versions;
    }

    private static bool IsLink(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;
    }

    private static DateTimeOffset Newest(DirectoryInfo dir)
    {
        var newest = dir.LastWriteTimeUtc;
        foreach (var file in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            newest = file.LastWriteTimeUtc > newest ? file.LastWriteTimeUtc : newest;
        }

        return new DateTimeOffset(newest, TimeSpan.Zero);
    }

    private int DeleteStalePartials(DirectoryInfo dir, DateTimeOffset now)
    {
        var deleted = 0;
        foreach (var part in dir.EnumerateFiles("*.part"))
        {
            if (part.LinkTarget is null && now - new DateTimeOffset(part.LastWriteTimeUtc, TimeSpan.Zero) >= MinAge && TryDelete(part))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>A folder entry by entry; a link inside is removed as a link, never followed.</summary>
    private bool DeleteTree(DirectoryInfo dir)
    {
        var complete = true;
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is null)
            {
                complete &= DeleteTree(sub);
            }
            else
            {
                complete &= TryDelete(entry);
            }
        }

        return complete && TryDelete(dir);
    }

    private bool TryDelete(FileSystemInfo entry)
    {
        try
        {
            if (entry is DirectoryInfo directory)
            {
                directory.Delete(recursive: false);
            }
            else
            {
                entry.Delete();
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Update storage: {Path} not removed: {Error}", entry.FullName, ex.Message);
            return false;
        }
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionName();

    [GeneratedRegex(@"/(?:stable|beta)/([0-9A-Za-z.+-]{1,64})/", RegexOptions.CultureInvariant)]
    private static partial Regex UrlFolder();
}
