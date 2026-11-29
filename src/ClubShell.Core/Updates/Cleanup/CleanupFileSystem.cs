namespace ClubShell.Core.Updates.Cleanup;

/// <summary>A file or folder as <see cref="ICleanupFileSystem"/> sees it.</summary>
/// <param name="Path">Full path.</param>
/// <param name="IsDirectory">A folder (or a link to one).</param>
/// <param name="IsReparsePoint">A symbolic link, junction or other reparse point: never followed, only the link itself is removed.</param>
/// <param name="Length">Size in bytes (0 for a folder).</param>
/// <param name="LastWriteUtc">Last write time.</param>
public sealed record CleanupEntry(string Path, bool IsDirectory, bool IsReparsePoint, long Length, DateTimeOffset LastWriteUtc);

/// <summary>The file system as the automatic cleanup (D-122) uses it; abstracted so the rules are tested on a fake one.</summary>
public interface ICleanupFileSystem
{
    /// <summary>The entry at <paramref name="path"/>, or <see langword="null"/> when nothing is there or it cannot be read.</summary>
    CleanupEntry? Stat(string path);

    /// <summary>The entries directly inside <paramref name="directory"/> (none when it is missing or unreadable). Never follows a link.</summary>
    IReadOnlyList<CleanupEntry> List(string directory);

    /// <summary>Deletes a file (or a link to one).</summary>
    void DeleteFile(string path);

    /// <summary>Deletes an empty folder, or a link to a folder without touching what it points to.</summary>
    void DeleteEmptyDirectory(string path);

    /// <summary>The text of a small file, or <see langword="null"/>.</summary>
    string? ReadAllText(string path);

    /// <summary>Free bytes on the drive of <paramref name="path"/>, or <see langword="null"/> when unknown.</summary>
    long? FreeBytes(string path);
}

/// <summary><see cref="ICleanupFileSystem"/> over the real disk.</summary>
public sealed class PhysicalCleanupFileSystem : ICleanupFileSystem
{
    /// <inheritdoc />
    public CleanupEntry? Stat(string path)
    {
        try
        {
            FileSystemInfo info = new FileInfo(path);
            if (!info.Exists)
            {
                info = new DirectoryInfo(path);
                if (!info.Exists)
                {
                    return null;
                }
            }

            return ToEntry(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CleanupEntry> List(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            if (!info.Exists)
            {
                return [];
            }

            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
            return [.. info.EnumerateFileSystemInfos("*", options).Select(ToEntry)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <inheritdoc />
    public void DeleteFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            info.Attributes &= ~FileAttributes.ReadOnly;
        }

        info.Delete();
    }

    /// <inheritdoc />
    public void DeleteEmptyDirectory(string path) => Directory.Delete(path, recursive: false);

    /// <inheritdoc />
    public string? ReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public long? FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static CleanupEntry ToEntry(FileSystemInfo info) => new(
        info.FullName,
        info is DirectoryInfo,
        info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null,
        info is FileInfo file ? file.Length : 0,
        new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
}
