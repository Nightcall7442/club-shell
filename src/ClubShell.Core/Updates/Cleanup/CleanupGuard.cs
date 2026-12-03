namespace ClubShell.Core.Updates.Cleanup;

/// <summary>
/// What the automatic cleanup (D-122) may delete: only inside ClubShell's own folders — <c>ProgramData\ClubShell</c>, the
/// install folder and the Shell's folder — each one rooted, not a drive root, with a <c>ClubShell</c> segment in its path
/// and not itself a link. A path is checked after normalisation (no <c>..</c> leaves a root) and with every folder from it up
/// to its root: a symbolic link or junction anywhere on the way refuses it, so nothing is ever deleted through a link.
/// Folders are deleted entry by entry; a link inside one is removed as a link, never followed.
/// </summary>
public sealed class CleanupGuard
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private readonly ICleanupFileSystem _fs;
    private readonly List<string> _roots = [];

    /// <summary>Creates the guard over <paramref name="roots"/>; a root that fails <see cref="IsAcceptableRoot"/> is left out.</summary>
    public CleanupGuard(ICleanupFileSystem fs, IEnumerable<string?> roots)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(roots);
        _fs = fs;
        foreach (var root in roots)
        {
            if (Normalize(root) is { } normalized && IsAcceptableRoot(normalized) && _fs.Stat(normalized) is not { IsReparsePoint: true }
                && !_roots.Exists(r => Same(r, normalized)))
            {
                _roots.Add(normalized);
            }
        }
    }

    /// <summary>The roots in use.</summary>
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>Files deleted so far.</summary>
    public int FilesDeleted { get; private set; }

    /// <summary>Folders deleted so far.</summary>
    public int DirectoriesDeleted { get; private set; }

    /// <summary>Bytes freed so far.</summary>
    public long BytesFreed { get; private set; }

    /// <summary>Deletions that failed (in use, access denied); they are tried again next time.</summary>
    public int Failures { get; private set; }

    /// <summary>
    /// A root the cleanup may work under: a full path, not a drive root, with a path segment containing <c>ClubShell</c>
    /// (<c>C:\ProgramData\ClubShell</c>, <c>C:\Program Files\ClubShell\Shell</c>).
    /// </summary>
    public static bool IsAcceptableRoot(string? path)
    {
        if (Normalize(path) is not { } full)
        {
            return false;
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(root.TrimEnd(Separators), full.TrimEnd(Separators), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return full[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Contains("ClubShell", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The full, normalised form of <paramref name="path"/> without a trailing separator; <see langword="null"/> when it is not a full path.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return null;
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? string.Empty;
            return full.Length > root.Length ? full.TrimEnd(Separators) : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary><see langword="true"/> when <paramref name="path"/> lies strictly inside <paramref name="directory"/> (case-insensitive, after normalisation).</summary>
    public static bool IsInside(string? directory, string? path)
    {
        if (Normalize(directory) is not { } dir || Normalize(path) is not { } full || full.Length <= dir.Length)
        {
            return false;
        }

        return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && Separators.Contains(full[dir.Length]);
    }

    /// <summary>Two paths name the same location (case-insensitive, after normalisation).</summary>
    public static bool Same(string? a, string? b) =>
        Normalize(a) is { } x && Normalize(b) is { } y && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

    /// <summary>The root that <paramref name="path"/> lies inside, or <see langword="null"/>.</summary>
    public string? RootOf(string? path) => _roots.FirstOrDefault(r => IsInside(r, path));

    /// <summary>
    /// <see langword="true"/> when <paramref name="path"/> may be deleted: inside a root, and neither it nor any folder between
    /// it and that root is a link (it may itself be a link: then only the link goes).
    /// </summary>
    public bool MayDelete(string? path, bool allowLinkItself = true)
    {
        if (Normalize(path) is not { } full || RootOf(full) is not { } root)
        {
            return false;
        }

        if (!allowLinkItself && _fs.Stat(full) is { IsReparsePoint: true })
        {
            return false;
        }

        for (var parent = Path.GetDirectoryName(full); parent is not null && IsInside(root, parent); parent = Path.GetDirectoryName(parent))
        {
            if (_fs.Stat(parent) is { IsReparsePoint: true })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Deletes a file after <see cref="MayDelete"/>; <see langword="false"/> when refused or it failed.</summary>
    public bool TryDeleteFile(CleanupEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsDirectory || !MayDelete(entry.Path))
        {
            return false;
        }

        try
        {
            _fs.DeleteFile(entry.Path);
            FilesDeleted++;
            BytesFreed += entry.IsReparsePoint ? 0 : entry.Length;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Failures++;
            return false;
        }
    }

    /// <summary>
    /// Deletes a folder and everything in it after <see cref="MayDelete"/>: files one by one, links as links, sub-folders
    /// the same way. <see langword="false"/> when refused or anything in it stayed (in use).
    /// </summary>
    public bool TryDeleteTree(string path)
    {
        if (!MayDelete(path) || _fs.Stat(path) is not { IsDirectory: true } entry)
        {
            return false;
        }

        return DeleteTree(entry, depth: 0);
    }

    private bool DeleteTree(CleanupEntry directory, int depth)
    {
        var complete = true;
        if (!directory.IsReparsePoint)
        {
            if (depth > 32)
            {
                return false;
            }

            foreach (var child in _fs.List(directory.Path))
            {
                complete &= child.IsDirectory ? DeleteTree(child, depth + 1) : TryDeleteFile(child);
            }
        }

        if (!complete)
        {
            return false;
        }

        try
        {
            _fs.DeleteEmptyDirectory(directory.Path);
            DirectoriesDeleted++;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Failures++;
            return false;
        }
    }
}
