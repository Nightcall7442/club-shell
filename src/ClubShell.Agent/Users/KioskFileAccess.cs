using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using ClubShell.Agent.Policy;
using ClubShell.Windows.Native;
using ClubShell.Windows.Sessions;
using Microsoft.Win32.SafeHandles;

namespace ClubShell.Agent.Users;

/// <summary>
/// File work with the kiosk user's rights. The Agent is LocalSystem, and the folders a player controls (the kiosk
/// profile, a game's folder) can hold a junction to anywhere, planted between any check and the use. Whatever the Agent
/// reads or writes there for the player therefore goes through here: Windows then refuses what the player could not
/// reach themselves. The Agent's own files (bundles, state) are opened outside.
/// </summary>
public interface IKioskFileAccess
{
    /// <summary>
    /// Runs the synchronous <paramref name="action"/> as the kiosk user. Throws <see cref="UnauthorizedAccessException"/>,
    /// without running it, when that is not possible.
    /// </summary>
    T Run<T>(Func<T> action);
}

/// <summary>Shortcuts over <see cref="IKioskFileAccess"/>.</summary>
public static class KioskFileAccessExtensions
{
    /// <summary><see cref="IKioskFileAccess.Run{T}"/> without a result.</summary>
    public static void Run(this IKioskFileAccess access, Action action)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(action);
        _ = access.Run(() =>
        {
            action();
            return true;
        });
    }
}

/// <summary>
/// <see cref="IKioskFileAccess"/> with a logon of the kiosk account made from the credentials the Agent holds, so it also
/// works when nobody is logged on, and drive letters a player defines in their own session do not apply. The logon is
/// made once per account; the token stays valid when the password rotates. The service runs without
/// SeImpersonatePrivilege: Windows lets a process impersonate a token its own logon session created with LogonUser.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KioskFileAccess : IKioskFileAccess, IDisposable
{
    private readonly IKioskCredentials _kiosk;
    private readonly ILogger<KioskFileAccess> _logger;
    private readonly object _gate = new();
    private SafeAccessTokenHandle? _token;
    private string? _tokenSid;
    private string? _refusedPassword;
    private bool _disposed;

    /// <summary>Creates the access.</summary>
    public KioskFileAccess(IKioskCredentials kiosk, ILogger<KioskFileAccess> logger)
    {
        _kiosk = kiosk;
        _logger = logger;
    }

    /// <inheritdoc />
    public T Run<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return WindowsIdentity.RunImpersonated(Token(), action);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _token?.Dispose();
            _token = null;
        }
    }

    private SafeAccessTokenHandle Token()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string sid = _kiosk.Sid;
            string password = _kiosk.Password;
            if (sid.Length == 0 || password.Length == 0)
            {
                throw new UnauthorizedAccessException("The kiosk account is not provisioned yet; its files are left alone.");
            }

            if (_token is not null && string.Equals(_tokenSid, sid, StringComparison.OrdinalIgnoreCase))
            {
                return _token;
            }

            // The same refused password again would only count towards the account's lockout.
            if (string.Equals(_refusedPassword, password, StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("The kiosk account could not be logged on; its files are left alone.");
            }

            try
            {
                using SafeTokenHandle logon = ProcessAsUser.LogonUser(_kiosk.UserName, ".", password);
                var token = new SafeAccessTokenHandle(logon.DangerousGetHandle());
                logon.SetHandleAsInvalid();

                // Not disposed: an action may still run with the old one (an account made again is rare).
                _token = token;
                _tokenSid = sid;
                _refusedPassword = null;
                return token;
            }
            catch (Win32Exception ex)
            {
                _refusedPassword = ex.NativeErrorCode == NativeConst.ERROR_LOGON_FAILURE ? password : null;
                _logger.LogWarning(ex, "Kiosk account {User} could not be logged on for file access", _kiosk.UserName);
                throw new UnauthorizedAccessException("The kiosk account could not be logged on; its files are left alone.", ex);
            }
        }
    }
}
