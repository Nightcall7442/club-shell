using System.Text.Json;
using ClubShell.Core.IO;

namespace ClubShell.Core.Updates;

/// <summary>What <see cref="AgentUpdateRunner"/> does with the installed files after the installer exits (D-124).</summary>
public interface IInstalledFiles
{
    /// <summary>Forces every installed file's data to the disk (<c>FlushFileBuffers</c>); returns how many were flushed.</summary>
    int Flush();

    /// <summary>Installed files whose content is damaged (zero bytes, JSON that does not parse, an executable without its header).</summary>
    IReadOnlyList<string> FindDamaged();
}

/// <summary>
/// The installed files under the given directories (<c>C:\Program Files\ClubShell</c> and <c>C:\ProgramData\ClubShell\themes</c>).
/// Windows Installer writes them through the file cache and returns before the data is on the disk: a power cut a few
/// seconds after an update left <c>appsettings.json</c> and the themes as zero bytes of the right length and the Agent
/// unable to start (SHELL_CHANGES 98). The runner flushes them before it starts the service and checks they read back.
/// </summary>
public sealed class InstalledFiles : IInstalledFiles
{
    private static readonly JsonDocumentOptions LenientJson = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private readonly IReadOnlyList<string> _directories;

    /// <summary>Creates the check over <paramref name="directories"/> (missing ones are skipped).</summary>
    public InstalledFiles(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        _directories = directories.Where(static d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <inheritdoc />
    public int Flush()
    {
        var flushed = 0;
        foreach (var file in Files())
        {
            if (AtomicFile.Flush(file))
            {
                flushed++;
            }
        }

        return flushed;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> FindDamaged()
    {
        var damaged = new List<string>();
        foreach (var file in Files())
        {
            try
            {
                if (IsDamaged(file))
                {
                    damaged.Add(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file held open by another process is not evidence of damage.
            }
        }

        return damaged;
    }

    /// <summary>
    /// <see langword="true"/> for a <c>.json</c> that is zeroed or does not parse, a <c>.pem</c> that is zeroed, or an
    /// <c>.exe</c> / <c>.dll</c> whose first bytes are not the <c>MZ</c> header.
    /// </summary>
    public static bool IsDamaged(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".json")
        {
            var bytes = File.ReadAllBytes(path);
            if (StateFile.LooksDamaged(bytes))
            {
                return true;
            }

            try
            {
                using var document = JsonDocument.Parse(bytes, LenientJson);
                return false;
            }
            catch (JsonException)
            {
                return true;
            }
        }

        if (extension == ".pem")
        {
            return StateFile.LooksDamaged(File.ReadAllBytes(path));
        }

        if (extension is ".exe" or ".dll")
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[2];
            return stream.ReadAtLeast(header, 2, throwOnEndOfStream: false) < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z';
        }

        return false;
    }

    private IEnumerable<string> Files()
    {
        foreach (var directory in _directories)
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!Path.GetFileName(file).Contains(StateFile.CorruptInfix, StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
        }
    }
}
