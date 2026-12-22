using System.Collections.Immutable;
using System.Text.Json;
using ClubShell.Agent.Users;
using ClubShell.Core.IO;

namespace ClubShell.Agent.Games.Accounts;

/// <summary>In-memory backups of small config files, restored (or deleted when they did not exist) on undo.</summary>
public sealed class FileBackups
{
    private readonly ProfileFiles _files;
    private readonly List<(string Path, byte[]? Content)> _entries = new();

    /// <summary>Creates an empty set over <paramref name="files"/>.</summary>
    public FileBackups(ProfileFiles files) => _files = files;

    /// <summary>Remembers what <paramref name="path"/> holds now; the first capture of a file counts.</summary>
    public async Task CaptureAsync(string path, CancellationToken cancellationToken)
    {
        if (_entries.Any(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _entries.Add((path, await _files.ReadAsync(path, cancellationToken).ConfigureAwait(false)));
    }

    /// <summary>Puts every captured file back; one that fails does not keep the others, and the first failure is thrown at the end.</summary>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        foreach ((string path, byte[]? content) in _entries)
        {
            try
            {
                await _files.PutAsync(path, content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            throw new IOException($"Not every launcher file was restored: {failure.Message}", failure);
        }
    }

    /// <summary>The injection's result, with <see cref="RestoreAsync"/> as its undo.</summary>
    public InjectionResult ToResult(string? extraArgs, IReadOnlyCollection<string>? problems = null) =>
        new(extraArgs, ImmutableDictionary<string, string>.Empty, _entries.Count == 0 ? null : RestoreAsync, problems is { Count: > 0 } ? string.Join("; ", problems) : null);
}

/// <summary>
/// The launchers' files in the kiosk profile, server-provided session files (<c>extra.files</c>: path → base64) included.
/// The player controls the profile, so every read and write runs with the kiosk user's rights
/// (<see cref="IKioskFileAccess"/>): a link planted there leads the Agent nowhere the player cannot go.
/// </summary>
public sealed class ProfileFiles
{
    private const long MaxFileBytes = 8 * 1024 * 1024;
    private readonly IKioskProfilePaths _profile;
    private readonly IKioskFileAccess _access;
    private readonly ILogger _logger;

    /// <summary>Creates the access to the profile's files.</summary>
    public ProfileFiles(IKioskProfilePaths profile, IKioskFileAccess access, ILogger logger)
    {
        _profile = profile;
        _access = access;
        _logger = logger;
    }

    /// <summary>A path below the local application data.</summary>
    public string Local(params string[] parts) => Path.Combine(new[] { _profile.LocalAppData }.Concat(parts).ToArray());

    /// <summary>A path below the roaming application data.</summary>
    public string Roaming(params string[] parts) => Path.Combine(new[] { _profile.RoamingAppData }.Concat(parts).ToArray());

    /// <summary>The file's content; <see langword="null"/> when there is none. Throws <see cref="IOException"/> for one too large to back up.</summary>
    public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken) => Task.Run(
        () => _access.Run<byte[]?>(() =>
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > MaxFileBytes)
                {
                    throw new IOException($"{path} is too large to back up");
                }

                byte[] content = new byte[stream.Length];
                stream.ReadExactly(content);
                return content;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }),
        cancellationToken);

    /// <summary>The file's text; <see langword="null"/> when there is no file.</summary>
    public async Task<string?> ReadTextAsync(string path, CancellationToken cancellationToken)
    {
        if (await ReadAsync(path, cancellationToken).ConfigureAwait(false) is not { } content)
        {
            return null;
        }

        using var reader = new StreamReader(new MemoryStream(content));
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The file's lines; <see langword="null"/> when there is no file.</summary>
    public async Task<List<string>?> ReadLinesAsync(string path, CancellationToken cancellationToken)
    {
        if (await ReadTextAsync(path, cancellationToken).ConfigureAwait(false) is not { } text)
        {
            return null;
        }

        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lines.Add(line);
        }

        return lines;
    }

    /// <summary>Writes the file, or deletes it when <paramref name="content"/> is <see langword="null"/>.</summary>
    public Task PutAsync(string path, byte[]? content, CancellationToken cancellationToken) => Task.Run(
        () => _access.Run(() =>
        {
            if (content is not null)
            {
                AtomicFile.WriteAllBytes(path, content);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }),
        cancellationToken);

    /// <summary>Backs the file up and writes <paramref name="text"/> to it.</summary>
    public async Task WriteTextAsync(string path, string text, FileBackups backups, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backups);
        await backups.CaptureAsync(path, cancellationToken).ConfigureAwait(false);
        await PutAsync(path, AtomicFile.Utf8NoBom.GetBytes(text), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Applies <c>extra.files</c>; returns how many files were written.</summary>
    public async Task<int> ApplyAsync(ActiveLease lease, FileBackups backups, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(backups);
        if (lease.Extra is not { ValueKind: JsonValueKind.Object } extra || !extra.TryGetProperty("files", out JsonElement files) || files.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        int written = 0;
        foreach (JsonProperty entry in files.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string target = Path.GetFullPath(Expand(entry.Name));
            if (!IsInsideProfile(target))
            {
                _logger.LogWarning("Refusing to write lease file outside the kiosk profile: {Path}", target);
                continue;
            }

            byte[] content;
            try
            {
                content = Convert.FromBase64String(entry.Value.GetString() ?? string.Empty);
            }
            catch (FormatException)
            {
                _logger.LogWarning("Lease file {Path} is not valid base64; skipped", target);
                continue;
            }

            await backups.CaptureAsync(target, cancellationToken).ConfigureAwait(false);
            await PutAsync(target, content, cancellationToken).ConfigureAwait(false);
            written++;
        }

        return written;
    }

    private string Expand(string path) => path
        .Replace("%LOCALAPPDATA%", _profile.LocalAppData, StringComparison.OrdinalIgnoreCase)
        .Replace("%APPDATA%", _profile.RoamingAppData, StringComparison.OrdinalIgnoreCase)
        .Replace("%USERPROFILE%", _profile.UserProfile, StringComparison.OrdinalIgnoreCase);

    private bool IsInsideProfile(string fullPath)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_profile.UserProfile)) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
