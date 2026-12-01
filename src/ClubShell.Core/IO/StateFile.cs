using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ClubShell.Core.IO;

/// <summary>
/// Reading the Agent's own state files so a damaged one never stops it (D-124): a file that is empty, holds zero bytes
/// (what a power cut leaves, SHELL_CHANGES 98) or does not parse is moved aside to <c>&lt;name&gt;.corrupt-&lt;UTC time&gt;</c>
/// with a warning, and the caller continues with its empty / default state. The newest <see cref="KeptCopies"/>
/// quarantined copies of a file are kept for diagnosis, older ones are deleted.
/// </summary>
public static class StateFile
{
    /// <summary>Quarantined copies kept per file.</summary>
    public const int KeptCopies = 3;

    /// <summary>Infix of a quarantined copy: <c>policies.json.corrupt-20261201T221800Z</c>.</summary>
    public const string CorruptInfix = ".corrupt-";

    /// <summary>
    /// <see langword="true"/> for content no ClubShell writer produces: empty, only whitespace, or any NUL byte (JSON and
    /// the plain-text markers never contain one; a file the power cut emptied is all NULs).
    /// </summary>
    public static bool LooksDamaged(ReadOnlySpan<byte> content)
    {
        if (content.IndexOf((byte)0) >= 0)
        {
            return true;
        }

        foreach (byte b in content)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Moves <paramref name="path"/> to <c>&lt;path&gt;.corrupt-&lt;UTC time&gt;</c> and logs a warning; returns the new path, or
    /// <see langword="null"/> when the file could not be moved (then it is deleted when possible, so the next start does
    /// not trip over it again). Never throws.
    /// </summary>
    public static string? Quarantine(string path, string reason, ILogger? logger = null, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string stamp = (now ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string target = path + CorruptInfix + stamp;
        for (var i = 1; File.Exists(target) && i < 100; i++)
        {
            target = path + CorruptInfix + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            File.Move(path, target, overwrite: true);
            logger?.LogWarning("State file {Path} is damaged ({Reason}); moved to {Target} and continuing without it", path, reason, target);
            Prune(path);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(path);
                logger?.LogWarning(ex, "State file {Path} is damaged ({Reason}) and could not be moved aside; deleted it", path, reason);
            }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(deleteError, "State file {Path} is damaged ({Reason}) and could not be moved aside or deleted; ignoring it", path, reason);
            }

            return null;
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> and parses it with <paramref name="parse"/>. A missing file gives
    /// <see langword="default"/>; a damaged one (<see cref="LooksDamaged"/>, or <paramref name="parse"/> throwing
    /// <see cref="JsonException"/>, <see cref="FormatException"/>, <see cref="InvalidDataException"/> or
    /// <see cref="NotSupportedException"/>) is quarantined and gives <see langword="default"/> too. I/O errors (a file
    /// locked by another writer) propagate, since the file itself may be fine.
    /// </summary>
    public static T? Read<T>(string path, Func<byte[], T?> parse, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parse);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }

        return Parse(path, bytes, parse, logger);
    }

    /// <summary>Asynchronous <see cref="Read{T}"/>.</summary>
    public static async Task<T?> ReadAsync<T>(string path, Func<byte[], T?> parse, ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parse);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }

        return Parse(path, bytes, parse, logger);
    }

    /// <summary>
    /// <see cref="Read{T}"/> for a binary file (DPAPI ciphertext, which may hold NUL bytes): damaged means empty or all
    /// zero bytes, or <paramref name="parse"/> throwing one of the parse exceptions or a
    /// <see cref="System.Security.Cryptography.CryptographicException"/>.
    /// </summary>
    public static T? ReadBinary<T>(string path, Func<byte[], T?> parse, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(parse);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }

        if (bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0)
        {
            _ = Quarantine(path, bytes.Length == 0 ? "empty" : $"{bytes.Length} zero bytes", logger);
            return default;
        }

        try
        {
            return parse(bytes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException or NotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            _ = Quarantine(path, ex.Message, logger);
            return default;
        }
    }

    /// <summary>Reads a JSON state file with <see cref="JsonSerializer"/> (see <see cref="Read{T}"/>).</summary>
    public static T? ReadJson<T>(string path, JsonSerializerOptions? options = null, ILogger? logger = null) =>
        Read(path, bytes => JsonSerializer.Deserialize<T>(bytes, options), logger);

    /// <summary>Reads a plain-text state file (UTF-8, trimmed); a damaged one is quarantined and gives <see langword="null"/>.</summary>
    public static string? ReadText(string path, ILogger? logger = null) =>
        Read(path, static bytes => AtomicFile.Utf8NoBom.GetString(bytes).Trim().TrimStart('﻿'), logger);

    private static T? Parse<T>(string path, byte[] bytes, Func<byte[], T?> parse, ILogger? logger)
    {
        if (LooksDamaged(bytes))
        {
            _ = Quarantine(path, bytes.Length == 0 ? "empty" : $"{bytes.Length} bytes, not text", logger);
            return default;
        }

        try
        {
            return parse(bytes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException or NotSupportedException)
        {
            _ = Quarantine(path, ex.Message, logger);
            return default;
        }
    }

    private static void Prune(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            string prefix = Path.GetFileName(path) + CorruptInfix;
            foreach (FileInfo old in new DirectoryInfo(directory).EnumerateFiles(prefix + "*")
                         .OrderByDescending(static f => f.Name, StringComparer.Ordinal)
                         .Skip(KeptCopies))
            {
                old.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Old quarantined copies are only diagnostics.
        }
    }
}
