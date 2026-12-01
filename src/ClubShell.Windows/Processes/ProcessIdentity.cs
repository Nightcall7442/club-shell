using System.Runtime.Versioning;
using ClubShell.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace ClubShell.Windows.Processes;

/// <summary>Who a process runs as: its token's user SID and whether the token is elevated.</summary>
/// <param name="Sid">User SID (<c>S-1-5-18</c> for LocalSystem).</param>
/// <param name="Elevated">The token is elevated (administrator rights, or LocalSystem).</param>
public sealed record ProcessIdentityInfo(string Sid, bool Elevated)
{
    /// <summary>LocalSystem's SID; its HKCU is <c>HKU\S-1-5-18</c>.</summary>
    public const string LocalSystemSid = "S-1-5-18";

    /// <summary>The process runs as LocalSystem.</summary>
    public bool IsLocalSystem => string.Equals(Sid, LocalSystemSid, StringComparison.OrdinalIgnoreCase);

    /// <summary>For the log: <c>S-1-5-21-… (elevated)</c>, <c>LocalSystem (elevated)</c>.</summary>
    public override string ToString() => (IsLocalSystem ? "LocalSystem" : Sid) + (Elevated ? " (elevated)" : " (not elevated)");
}

/// <summary>
/// D-126: reads a running process's identity, so the log says as whom a game and its children ran — a game started with
/// administrator rights on a PC whose kiosk account is no administrator runs as LocalSystem, and its HKCU is not the
/// player's.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ProcessIdentity
{
    /// <summary>The identity of <paramref name="pid"/>, or <see langword="null"/> when it is gone or cannot be read.</summary>
    public static ProcessIdentityInfo? Of(int pid)
    {
        if (pid <= 4)
        {
            return null;
        }

        using SafeProcessHandle process = Kernel32.OpenProcess(NativeConst.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (process.IsInvalid || !Advapi32.OpenProcessToken(process, NativeConst.TOKEN_QUERY, out SafeTokenHandle token))
        {
            return null;
        }

        using (token)
        {
            if (Advapi32.GetTokenUserSid(token) is not { } sid)
            {
                return null;
            }

            bool elevated = Advapi32.TryGetTokenDword(token, TOKEN_INFORMATION_CLASS.TokenElevation, out uint value) && value != 0;
            return new ProcessIdentityInfo(sid, elevated);
        }
    }

    /// <summary><see cref="Of"/> for the log: the identity, or <c>unknown</c>.</summary>
    public static string Describe(int pid) => Of(pid)?.ToString() ?? "unknown";
}
