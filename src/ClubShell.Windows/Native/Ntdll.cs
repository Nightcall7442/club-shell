#pragma warning disable CA1707 // identifiers should not contain underscores (Win32 names)

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ClubShell.Windows.Native;

/// <summary>
/// ntdll.dll P/Invokes: only what Win32 has no equivalent for, opening a file relative to an open directory handle
/// (see <see cref="Storage.NoFollowDirectory"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class Ntdll
{
    private const string Lib = "ntdll.dll";

    /// <summary>
    /// Returns an NTSTATUS (0 or positive = success; see <see cref="RtlNtStatusToDosError"/>). With
    /// <see cref="LSA_OBJECT_ATTRIBUTES.RootDirectory"/> set, the object name is relative to that directory handle.
    /// </summary>
    [LibraryImport(Lib)]
    public static unsafe partial int NtCreateFile(out nint FileHandle, uint DesiredAccess, LSA_OBJECT_ATTRIBUTES* ObjectAttributes, out IO_STATUS_BLOCK IoStatusBlock, long* AllocationSize, uint FileAttributes, uint ShareAccess, uint CreateDisposition, uint CreateOptions, nint EaBuffer, uint EaLength);

    /// <summary>Win32 error code of an NTSTATUS.</summary>
    [LibraryImport(Lib)]
    public static partial uint RtlNtStatusToDosError(int Status);
}
