using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClubShell.Windows.Native;

namespace ClubShell.Agent.Games;

/// <summary>
/// Whether a player could replace an executable that is about to run with administrator rights («Запускать с правами
/// администратора»): then their own program would get those rights. Asked of Windows itself, by opening the executable,
/// its folder and every folder above with the player's rights; nothing is changed.
/// </summary>
public static class AdminExecutable
{
    private const int MaxLinks = 16;
    private const uint Take = NativeConst.WRITE_DAC | NativeConst.WRITE_OWNER;
    private const uint Replace = NativeConst.DELETE | NativeConst.FILE_DELETE_CHILD;
    private const string PlayersReadOnly = "/inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX";

    /// <summary>
    /// Why <paramref name="exe"/> must not be started with administrator rights, naming every place a player can change
    /// and the command that closes it; <see langword="null"/> when none can be.
    /// </summary>
    /// <param name="exe">Full path of the executable.</param>
    /// <param name="open">Opens a path (a link itself, not its target) for one access right as the player and returns 0 or the Win32 error.</param>
    /// <param name="linkTarget">Immediate target of a link, <see langword="null"/> for anything else.</param>
    public static string? Refusal(string exe, Func<string, uint, int> open, Func<string, string?> linkTarget)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exe);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(linkTarget);
        var fixes = new List<string>();
        string? path = exe.Replace('/', '\\');
        for (int links = 0; path is not null; links++)
        {
            if (links > MaxLinks)
            {
                return $"{exe} is behind too many links to be checked";
            }

            string[] parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0].Length != 2 || parts[0][1] != ':')
            {
                return $"{path} is not on a local disk, so it cannot be checked that players cannot replace it";
            }

            string current = parts[0] + "\\";
            string? next = null;
            for (int i = 0; i < parts.Length && next is null; i++)
            {
                if (i > 0)
                {
                    current = i == 1 ? current + parts[i] : current + "\\" + parts[i];
                }

                string? target = i == 0 ? null : linkTarget(current);
                bool isExe = i == parts.Length - 1;
                bool holdsExe = i == parts.Length - 2;
                uint content = target is not null ? NativeConst.FILE_WRITE_DATA | NativeConst.FILE_WRITE_ATTRIBUTES
                    : isExe || holdsExe ? NativeConst.FILE_WRITE_DATA | NativeConst.FILE_APPEND_DATA
                    : 0;

                // The root of a disk can be neither deleted nor renamed, whatever its rights say.
                uint replace = isExe || i == 0 ? Replace & ~(isExe ? NativeConst.FILE_DELETE_CHILD : NativeConst.DELETE) : Replace;
                uint granted = 0;
                foreach (uint right in Bits(content | replace | Take))
                {
                    int error = open(current, right);
                    if (error is 0 or NativeConst.ERROR_SHARING_VIOLATION)
                    {
                        granted |= right;
                    }
                    else if (error is not (NativeConst.ERROR_ACCESS_DENIED or NativeConst.ERROR_WRITE_PROTECT))
                    {
                        return $"it could not be checked that players cannot replace {current} (Win32 error {error})";
                    }
                }

                if (granted != 0)
                {
                    string quoted = i == 0 ? current : $"\"{current}\"";
                    fixes.Add("icacls " + quoted + " " + ((granted & ~Replace) == 0 && !isExe && !holdsExe ? "/deny *S-1-5-32-545:(DE,DC)" : isExe ? "/reset" : PlayersReadOnly));
                }

                if (target is not null)
                {
                    string resolved = target.StartsWith(@"\\?\", StringComparison.Ordinal) ? target[4..] : target;
                    bool full = resolved.Contains(':', StringComparison.Ordinal) || resolved.StartsWith('\\');
                    string rest = string.Join('\\', parts[(i + 1)..]);
                    next = Normalize((full ? resolved : string.Join('\\', parts[..i]) + "\\" + resolved).TrimEnd('\\') + (rest.Length > 0 ? "\\" + rest : string.Empty));
                }
            }

            path = next;
        }

        return fixes.Count == 0
            ? null
            : $"players can replace {exe}, which would then run with administrator rights. On an administrator's command line: {string.Join(" ; ", fixes.Distinct(StringComparer.OrdinalIgnoreCase))}";
    }

    /// <summary><see cref="Refusal(string, Func{string, uint, int}, Func{string, string})"/> against the real disk; run it with the player's rights.</summary>
    [SupportedOSPlatform("windows")]
    public static string? Refusal(string exe) => Refusal(exe, Open, path =>
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ? new FileInfo(path).LinkTarget : null);

    [SupportedOSPlatform("windows")]
    private static int Open(string path, uint right)
    {
        using SafeDeviceHandle handle = Kernel32.CreateFileW(
            path,
            right,
            NativeConst.FILE_SHARE_READ | NativeConst.FILE_SHARE_WRITE | NativeConst.FILE_SHARE_DELETE,
            0,
            NativeConst.OPEN_EXISTING,
            NativeConst.FILE_FLAG_BACKUP_SEMANTICS | NativeConst.FILE_FLAG_OPEN_REPARSE_POINT,
            0);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    private static IEnumerable<uint> Bits(uint mask)
    {
        for (uint bit = 1; bit != 0 && bit <= mask; bit <<= 1)
        {
            if ((mask & bit) != 0)
            {
                yield return bit;
            }
        }
    }

    /// <summary>Resolves <c>.</c> and <c>..</c> of a relative link's target.</summary>
    private static string Normalize(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return path;
        }

        var parts = new List<string>();
        foreach (string part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".." && parts.Count > 1)
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part is not ("." or ".."))
            {
                parts.Add(part);
            }
        }

        return string.Join('\\', parts);
    }
}
