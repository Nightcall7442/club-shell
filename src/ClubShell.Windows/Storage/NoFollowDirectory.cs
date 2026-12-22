using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using ClubShell.Windows.Native;

namespace ClubShell.Windows.Storage;

/// <summary>What to do with a link (junction, symbolic link, any reparse point) where a directory is expected.</summary>
public enum LinkAction
{
    /// <summary>Refuse it: an <see cref="IOException"/>.</summary>
    Refuse,

    /// <summary>Remove the link itself (never what it points to); the directory then does not exist.</summary>
    Remove,
}

/// <summary>What <see cref="NoFollowDirectory.DeleteContents"/> did.</summary>
/// <param name="FreedBytes">Size of the deleted files.</param>
/// <param name="Failed">Entries that could not be deleted.</param>
public sealed record DeleteContentsResult(long FreedBytes, int Failed);

/// <summary>
/// An open directory in a tree a player controls, for the Agent, which works there as LocalSystem. A junction needs no
/// right to create, so a path under such a tree may lead anywhere by the time it is used, however it was checked before.
/// Here every step is opened relative to the handle of the directory above it, without following links, and work is done
/// through that handle: what was looked at is what is changed.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NoFollowDirectory : IDisposable
{
    /// <summary>How deep <see cref="DeleteContents"/> goes; a player can nest directories deeper than the stack of a service thread.</summary>
    public const int MaxDepth = 256;

    private const uint ShareAll = NativeConst.FILE_SHARE_READ | NativeConst.FILE_SHARE_WRITE | NativeConst.FILE_SHARE_DELETE;
    private const uint ListAccess = NativeConst.FILE_READ_DATA | NativeConst.FILE_TRAVERSE | NativeConst.FILE_READ_ATTRIBUTES | NativeConst.SYNCHRONIZE;
    private const uint SecurityAccess = NativeConst.READ_CONTROL | NativeConst.WRITE_DAC | NativeConst.WRITE_OWNER;
    private const int ListBufferSize = 64 * 1024;

    private readonly SafeDeviceHandle _handle;

    private NoFollowDirectory(SafeDeviceHandle handle, string path)
    {
        _handle = handle;
        FullPath = path;
    }

    /// <summary>Path the directory was opened by (for messages; never opened again).</summary>
    public string FullPath { get; }

    /// <summary>Opens a directory no player can replace (a volume root, <c>C:\Users</c>); links on the way are followed.</summary>
    public static NoFollowDirectory OpenTrusted(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SafeDeviceHandle handle = Kernel32.CreateFileW(path, ListAccess, ShareAll, 0, NativeConst.OPEN_EXISTING, NativeConst.FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (handle.IsInvalid)
        {
            int error = Win32Error.Last();
            handle.Dispose();
            throw Failure(error, path);
        }

        return new NoFollowDirectory(handle, path);
    }

    /// <summary>
    /// Opens the absolute <paramref name="path"/> from its volume root down. A link above the last component is refused;
    /// <paramref name="onLink"/> decides about the last one. <see langword="null"/> when it does not exist, unless
    /// <paramref name="create"/>.
    /// </summary>
    public static NoFollowDirectory? Open(string path, LinkAction onLink, bool create = false, bool forSecurity = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? throw new ArgumentException("Not an absolute path.", nameof(path));
        using NoFollowDirectory volume = OpenTrusted(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar);
        return volume.OpenDescendant(full[root.Length..], onLink, create, forSecurity);
    }

    /// <summary>
    /// Opens <paramref name="relative"/> (one or more names below this directory). A link above the last name is refused;
    /// <paramref name="onLink"/> decides about the last one. <see langword="null"/> when it does not exist, unless
    /// <paramref name="create"/>; <paramref name="forSecurity"/> opens it for <see cref="SetSecurity"/>.
    /// </summary>
    public NoFollowDirectory? OpenDescendant(string relative, LinkAction onLink, bool create = false, bool forSecurity = false)
    {
        ArgumentNullException.ThrowIfNull(relative);
        string[] names = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0 || names.Any(n => n is "." or ".."))
        {
            throw new ArgumentException($"'{relative}' does not name a directory below {FullPath}.", nameof(relative));
        }

        NoFollowDirectory? current = null;
        for (int i = 0; i < names.Length; i++)
        {
            bool last = i == names.Length - 1;
            using NoFollowDirectory? parent = current;
            current = (parent ?? this).OpenChild(names[i], last ? onLink : LinkAction.Refuse, create, last && forSecurity);
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// Sets owner and DACL of exactly this directory. Its children keep what they have (new ones inherit), so nothing a
    /// player put inside is walked.
    /// </summary>
    public void SetSecurity(DirectorySecurity security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!Advapi32.SetKernelObjectSecurity(_handle, NativeConst.OWNER_SECURITY_INFORMATION | NativeConst.DACL_SECURITY_INFORMATION, security.GetSecurityDescriptorBinaryForm()))
        {
            throw Failure(Win32Error.Last(), FullPath);
        }
    }

    /// <summary>
    /// Deletes everything in this directory, which stays. A link inside is removed, never followed. What cannot be deleted
    /// (in use, access denied) is reported to <paramref name="onError"/> and left.
    /// </summary>
    public DeleteContentsResult DeleteContents(Action<string, Exception>? onError = null) => DeleteContents(0, onError);

    /// <inheritdoc />
    public void Dispose() => _handle.Dispose();

    private DeleteContentsResult DeleteContents(int depth, Action<string, Exception>? onError)
    {
        long freed = 0;
        while (true)
        {
            // Deleting while listing may skip entries on some file systems: list again until a pass deletes nothing.
            bool deleted = false;
            var failures = new List<(string Path, Exception Error)>();
            int failedBelow = 0;
            foreach (Entry entry in List())
            {
                string path = Path.Combine(FullPath, entry.Name);
                try
                {
                    DeleteContentsResult result = Delete(entry, path, depth, (p, ex) => failures.Add((p, ex)));
                    freed += result.FreedBytes;
                    failedBelow += result.Failed;
                    deleted |= result.Failed == 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add((path, ex));
                    failedBelow++;
                }
            }

            if (deleted && failedBelow == 0)
            {
                continue;
            }

            foreach ((string path, Exception error) in failures)
            {
                onError?.Invoke(path, error);
            }

            return new DeleteContentsResult(freed, failedBelow);
        }
    }

    private DeleteContentsResult Delete(Entry entry, string path, int depth, Action<string, Exception> onError)
    {
        const uint directory = (uint)FileAttributes.Directory;
        const uint reparse = (uint)FileAttributes.ReparsePoint;
        const uint readOnly = (uint)FileAttributes.ReadOnly;
        bool descend = (entry.Attributes & (directory | reparse)) == directory;
        uint access = NativeConst.DELETE
            | (descend ? ListAccess : NativeConst.FILE_READ_ATTRIBUTES | NativeConst.SYNCHRONIZE)
            | ((entry.Attributes & readOnly) != 0 ? NativeConst.FILE_WRITE_ATTRIBUTES : 0);
        using SafeDeviceHandle handle = OpenRelative(entry.Name, access, NativeConst.FILE_OPEN, 0, out int error)
            ?? throw Failure(error, path);
        long freed = 0;

        // What the handle is, not what the listing said: the name may lead to something else by now.
        if (descend && (Attributes(handle, path) & (directory | reparse)) == directory)
        {
            if (depth >= MaxDepth)
            {
                throw new IOException($"{path}: nested too deep to delete");
            }

            using var child = new NoFollowDirectory(handle, path);
            DeleteContentsResult inside = child.DeleteContents(depth + 1, onError);
            if (inside.Failed > 0)
            {
                return inside;
            }

            freed = inside.FreedBytes;
            MarkDeleted(handle, entry.Attributes, path);
        }
        else
        {
            MarkDeleted(handle, entry.Attributes, path);
            freed = entry.Size;
        }

        return new DeleteContentsResult(freed, 0);
    }

    private NoFollowDirectory? OpenChild(string name, LinkAction onLink, bool create, bool forSecurity)
    {
        string path = Path.Combine(FullPath, name);
        uint access = ListAccess | (forSecurity ? SecurityAccess : 0);
        for (int attempt = 0; ; attempt++)
        {
            SafeDeviceHandle? handle = OpenRelative(name, access, NativeConst.FILE_OPEN, 0, out int error);
            if (handle is not null)
            {
                uint attributes;
                try
                {
                    attributes = Attributes(handle, path);
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }

                if ((attributes & (uint)FileAttributes.ReparsePoint) == 0)
                {
                    if ((attributes & (uint)FileAttributes.Directory) != 0)
                    {
                        return new NoFollowDirectory(handle, path);
                    }

                    handle.Dispose();
                    throw new IOException($"{path} is a file where a directory is expected");
                }

                handle.Dispose();
                if (onLink == LinkAction.Refuse || attempt >= 3)
                {
                    throw new IOException($"{path} is a link (junction or symbolic link) where a directory is expected; not followed");
                }

                RemoveLink(name, path);
                if (!create)
                {
                    return null;
                }
            }
            else if (error is not (NativeConst.ERROR_FILE_NOT_FOUND or NativeConst.ERROR_PATH_NOT_FOUND))
            {
                throw Failure(error, path);
            }
            else if (!create)
            {
                return null;
            }

            handle = OpenRelative(name, access, NativeConst.FILE_CREATE, NativeConst.FILE_DIRECTORY_FILE, out error);
            if (handle is not null)
            {
                return new NoFollowDirectory(handle, path);
            }

            // Somebody made it in between: look at what it is.
            if (error != NativeConst.ERROR_ALREADY_EXISTS || attempt >= 3)
            {
                throw Failure(error, path);
            }
        }
    }

    private void RemoveLink(string name, string path)
    {
        using SafeDeviceHandle? link = OpenRelative(name, NativeConst.DELETE | NativeConst.FILE_READ_ATTRIBUTES | NativeConst.FILE_WRITE_ATTRIBUTES | NativeConst.SYNCHRONIZE, NativeConst.FILE_OPEN, 0, out int error);
        if (link is null)
        {
            throw Failure(error, path);
        }

        uint attributes = Attributes(link, path);
        if ((attributes & (uint)FileAttributes.ReparsePoint) != 0)
        {
            MarkDeleted(link, attributes, path);
        }
    }

    /// <summary>Opens or creates one name in this directory without following it; <see langword="null"/> and the Win32 error on failure.</summary>
    private unsafe SafeDeviceHandle? OpenRelative(string name, uint access, uint disposition, uint options, out int error)
    {
        if (name.Length * sizeof(char) > ushort.MaxValue - sizeof(char))
        {
            throw new PathTooLongException(name);
        }

        bool added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
            fixed (char* chars = name)
            {
                var objectName = new LSA_UNICODE_STRING
                {
                    Length = (ushort)(name.Length * sizeof(char)),
                    MaximumLength = (ushort)(name.Length * sizeof(char)),
                    Buffer = (nint)chars,
                };
                LSA_OBJECT_ATTRIBUTES attributes = LSA_OBJECT_ATTRIBUTES.Create();
                attributes.RootDirectory = _handle.DangerousGetHandle();
                attributes.ObjectName = (nint)(&objectName);
                attributes.Attributes = NativeConst.OBJ_CASE_INSENSITIVE;
                int status = Ntdll.NtCreateFile(
                    out nint opened,
                    access,
                    &attributes,
                    out _,
                    null,
                    NativeConst.FILE_ATTRIBUTE_NORMAL,
                    ShareAll,
                    disposition,
                    options | NativeConst.FILE_OPEN_REPARSE_POINT | NativeConst.FILE_OPEN_FOR_BACKUP_INTENT | NativeConst.FILE_SYNCHRONOUS_IO_NONALERT,
                    0,
                    0);
                if (status >= 0)
                {
                    error = 0;
                    return new SafeDeviceHandle(opened, ownsHandle: true);
                }

                error = (int)Ntdll.RtlNtStatusToDosError(status);
                return null;
            }
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    private static unsafe uint Attributes(SafeDeviceHandle handle, string path)
    {
        FILE_ATTRIBUTE_TAG_INFO info = default;
        if (!Kernel32.GetFileInformationByHandleEx(handle, NativeConst.FileAttributeTagInfo, (nint)(&info), (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO)))
        {
            throw Failure(Win32Error.Last(), path);
        }

        return info.FileAttributes;
    }

    private static unsafe void MarkDeleted(SafeDeviceHandle handle, uint attributes, string path)
    {
        if ((attributes & (uint)FileAttributes.ReadOnly) != 0)
        {
            var basic = new FILE_BASIC_INFO { FileAttributes = NativeConst.FILE_ATTRIBUTE_NORMAL };
            if (!Kernel32.SetFileInformationByHandle(handle, NativeConst.FileBasicInfo, (nint)(&basic), (uint)sizeof(FILE_BASIC_INFO)))
            {
                throw Failure(Win32Error.Last(), path);
            }
        }

        // FILE_DISPOSITION_INFO is one BOOLEAN; the entry goes when the handle is closed.
        byte delete = 1;
        if (!Kernel32.SetFileInformationByHandle(handle, NativeConst.FileDispositionInfo, (nint)(&delete), sizeof(byte)))
        {
            throw Failure(Win32Error.Last(), path);
        }
    }

    /// <summary>One listing of this directory from its start, a buffer at a time.</summary>
    private IEnumerable<Entry> List()
    {
        for (int infoClass = NativeConst.FileFullDirectoryRestartInfo; ReadEntries(infoClass) is { } entries; infoClass = NativeConst.FileFullDirectoryInfo)
        {
            foreach (Entry entry in entries)
            {
                yield return entry;
            }
        }
    }

    private List<Entry>? ReadEntries(int infoClass)
    {
        nint buffer = Marshal.AllocHGlobal(ListBufferSize);
        try
        {
            if (!Kernel32.GetFileInformationByHandleEx(_handle, infoClass, buffer, ListBufferSize))
            {
                int error = Win32Error.Last();
                return error is NativeConst.ERROR_NO_MORE_FILES or NativeConst.ERROR_FILE_NOT_FOUND ? null : throw Failure(error, FullPath);
            }

            // FILE_FULL_DIR_INFO: NextEntryOffset 0, EndOfFile 40, FileAttributes 56, FileNameLength (bytes) 60, FileName 68.
            var entries = new List<Entry>();
            nint at = buffer;
            while (true)
            {
                string name = Marshal.PtrToStringUni(at + 68, Marshal.ReadInt32(at, 60) / sizeof(char));
                if (name is not ("." or ".."))
                {
                    entries.Add(new Entry(name, (uint)Marshal.ReadInt32(at, 56), Marshal.ReadInt64(at, 40)));
                }

                int next = Marshal.ReadInt32(at);
                if (next == 0)
                {
                    return entries;
                }

                at += next;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static Exception Failure(int error, string path)
    {
        string message = $"{path}: {new Win32Exception(error).Message}";
        return error == NativeConst.ERROR_ACCESS_DENIED
            ? new UnauthorizedAccessException(message)
            : new IOException(message, HResult.FromWin32(error));
    }

    private readonly record struct Entry(string Name, uint Attributes, long Size);
}
