using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ClubShell.Core.IO;

/// <summary>
/// Crash-safe file writes (D-124). A power cut right after <c>File.WriteAllText</c> / <c>File.Move</c> left NTFS files
/// with their new length but no data — all zero bytes (<c>appsettings.json</c>, <c>policies.json</c>,
/// <c>crash-history.json</c>, <c>pending-update\shell.json</c> on club PCs, SHELL_CHANGES 98): the metadata reached the
/// journal, the data was still in the cache. Every write goes the same way instead: a temporary file next to the target
/// (same volume), its data flushed to the disk (<see cref="FileStream.Flush(bool)"/> = <c>FlushFileBuffers</c>), then moved
/// over the target with <c>MoveFileEx(MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)</c> on Windows (a plain rename
/// elsewhere). After a crash the target is either the old file or the new one, never a hole.
/// </summary>
public static class AtomicFile
{
    /// <summary>UTF-8 without a byte-order mark, the encoding of every ClubShell JSON file.</summary>
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private const int MoveFileReplaceExisting = 0x1;
    private const int MoveFileWriteThrough = 0x8;

    /// <summary>A temporary path next to <paramref name="path"/> (same directory, so the final move is a rename).</summary>
    public static string TempPathFor(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
    }

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/> through a flushed temporary file.</summary>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        EnsureDirectory(path);
        string temp = TempPathFor(path);
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            Commit(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Asynchronous <see cref="WriteAllBytes(string, ReadOnlySpan{byte})"/>.</summary>
    public static async Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        EnsureDirectory(path);
        string temp = TempPathFor(path);
        try
        {
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            Commit(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Writes <paramref name="text"/> (UTF-8 without BOM unless <paramref name="encoding"/> says otherwise).</summary>
    public static void WriteAllText(string path, string text, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        WriteAllBytes(path, Bytes(text, encoding));
    }

    /// <summary>Asynchronous <see cref="WriteAllText"/>.</summary>
    public static Task WriteAllTextAsync(string path, string text, Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return WriteAllBytesAsync(path, Bytes(text, encoding), cancellationToken);
    }

    /// <summary>Writes the lines, each followed by <see cref="Environment.NewLine"/>.</summary>
    public static Task WriteAllLinesAsync(string path, IEnumerable<string> lines, Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var builder = new StringBuilder();
        foreach (string line in lines)
        {
            builder.Append(line).Append(Environment.NewLine);
        }

        return WriteAllTextAsync(path, builder.ToString(), encoding, cancellationToken);
    }

    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/> through a flushed temporary file.</summary>
    public static void Copy(string source, string destination)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        EnsureDirectory(destination);
        string temp = TempPathFor(destination);
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            Commit(temp, destination);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>
    /// Moves a temporary file whose data the caller has already flushed (<see cref="FileStream.Flush(bool)"/> with
    /// <see langword="true"/>) over <paramref name="path"/>, replacing it, with the rename itself written through.
    /// </summary>
    public static void Commit(string tempPath, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(tempPath);
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows())
        {
            if (!NativeMethods.MoveFileExW(tempPath, path, MoveFileReplaceExisting | MoveFileWriteThrough))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new IOException($"Could not move '{tempPath}' to '{path}': {new Win32Exception(error).Message}", unchecked((int)0x80070000) | error);
            }

            return;
        }

        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>Flushes an existing file's data to the disk (<c>FlushFileBuffers</c>); <see langword="false"/> when it cannot be opened for writing.</summary>
    public static bool Flush(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[] Bytes(string text, Encoding? encoding)
    {
        Encoding effective = encoding ?? Utf8NoBom;
        byte[] preamble = effective.GetPreamble();
        byte[] body = effective.GetBytes(text);
        if (preamble.Length == 0)
        {
            return body;
        }

        byte[] all = new byte[preamble.Length + body.Length];
        preamble.CopyTo(all, 0);
        body.CopyTo(all, preamble.Length);
        return all;
    }

    private static void EnsureDirectory(string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stray temporary file is harmless; the next write uses a new name.
        }
    }

    private static class NativeMethods
    {
#pragma warning disable SYSLIB1054 // DllImport keeps Core free of AllowUnsafeBlocks; one call per file write.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, int dwFlags);
#pragma warning restore SYSLIB1054
    }
}
