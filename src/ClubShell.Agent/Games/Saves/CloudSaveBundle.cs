using System.IO.Compression;
using ClubShell.Agent.Users;

namespace ClubShell.Agent.Games.Saves;

/// <summary>
/// The zip of a pooled account's save directory, platform-neutral (unit-tested on any OS). The save directory is in a
/// folder the player controls, so it is read and written with the kiosk user's rights (<see cref="IKioskFileAccess"/>);
/// the zip is in the Agent's own folder and opened by the Agent. A bundle that would grow beyond the limits is refused:
/// the player packs it, and a few megabytes of zip can hold a full disk.
/// </summary>
public static class CloudSaveBundle
{
    /// <summary>Most entries in a bundle.</summary>
    public const int MaxEntries = 20_000;

    /// <summary>How much larger than the zip limit the files may be together.</summary>
    public const int MaxExpansion = 20;

    private static readonly EnumerationOptions NoLinks = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device,
    };

    /// <summary>Zips <paramref name="saveDir"/> (links in it are left out) to <paramref name="zipPath"/>.</summary>
    /// <exception cref="InvalidDataException">More than <paramref name="maxBytes"/> or <paramref name="maxEntries"/>.</exception>
    public static void Pack(IKioskFileAccess access, string saveDir, string zipPath, long maxBytes, int maxEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        List<(string Path, bool Directory)> entries = access.Run(() => EntriesOf(saveDir, maxEntries));
        long left = maxBytes;
        using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach ((string path, bool directory) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(saveDir, path).Replace(Path.DirectorySeparatorChar, '/');
            if (directory)
            {
                _ = zip.CreateEntry(name + "/");
                continue;
            }

            using FileStream input = access.Run(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            DateTime written = File.GetLastWriteTime(input.SafeFileHandle);
            if (written.Year is >= 1980 and <= 2107)
            {
                entry.LastWriteTime = written;
            }

            using Stream output = entry.Open();
            left = Copy(input, output, left, cancellationToken);
        }
    }

    /// <summary>Extracts <paramref name="zipPath"/> over <paramref name="saveDir"/>.</summary>
    /// <exception cref="InvalidDataException">More than <paramref name="maxBytes"/> or <paramref name="maxEntries"/>, or an entry outside the directory.</exception>
    public static void Unpack(IKioskFileAccess access, string zipPath, string saveDir, long maxBytes, int maxEntries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > maxEntries)
        {
            throw new InvalidDataException($"Bundle holds {zip.Entries.Count} entries, above the limit of {maxEntries}");
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(saveDir)) + Path.DirectorySeparatorChar;
        var targets = new List<(ZipArchiveEntry Entry, string Path)>(zip.Entries.Count);
        long declared = 0;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string path = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Bundle entry '{entry.FullName}' is outside the save directory");
            }

            // Saturating: the sizes in the zip are whatever its author wrote.
            declared = entry.Length > maxBytes - declared ? maxBytes + 1 : declared + entry.Length;
            if (declared > maxBytes)
            {
                throw new InvalidDataException($"Bundle expands to more than {maxBytes} bytes");
            }

            targets.Add((entry, path));
        }

        access.Run(() =>
        {
            Directory.CreateDirectory(root);
            long left = maxBytes;
            foreach ((ZipArchiveEntry entry, string path) in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(path);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (Stream input = entry.Open())
                using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    left = Copy(input, output, left, cancellationToken);
                }

                File.SetLastWriteTime(path, entry.LastWriteTime.DateTime);
            }
        });
    }

    private static List<(string Path, bool Directory)> EntriesOf(string saveDir, int maxEntries)
    {
        var entries = new List<(string, bool)>();
        foreach (FileSystemInfo info in new DirectoryInfo(saveDir).EnumerateFileSystemInfos("*", NoLinks))
        {
            // A directory with files is made by its files; only an empty one needs its own entry.
            bool directory = info is DirectoryInfo;
            if (directory && ((DirectoryInfo)info).EnumerateFileSystemInfos().Any())
            {
                continue;
            }

            entries.Add((info.FullName, directory));
            if (entries.Count > maxEntries)
            {
                throw new InvalidDataException($"Save directory holds more than {maxEntries} files");
            }
        }

        return entries;
    }

    /// <summary>Copies at most <paramref name="left"/> bytes and returns what is left of them.</summary>
    private static long Copy(Stream input, Stream output, long left, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            left -= read;
            if (left < 0)
            {
                throw new InvalidDataException("Bundle is above the size limit once expanded");
            }

            output.Write(buffer.AsSpan(0, read));
        }

        return left;
    }
}
