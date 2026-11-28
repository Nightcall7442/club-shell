using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Core.Security;

/// <summary>
/// Supplies raw hardware identifiers (baseboard serial, CPU id, SMBIOS system UUID, primary MAC, …). The Windows layer
/// implements it over WMI; <see cref="BasicHardwareIdSource"/> is the platform-neutral fallback.
/// </summary>
public interface IHardwareIdSource
{
    /// <summary>Raw components in a stable order; unusable values (empty, OEM placeholders) are filtered by <see cref="Hwid"/>.</summary>
    Task<IReadOnlyList<string>> GetComponentsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The machine identity the server recognises a PC by when its HWID changed (D-110): the Windows <c>MachineGuid</c> and the
/// MACs of the physical network adapters. A clone made without sysprep shares the <c>MachineGuid</c>, never the MACs.
/// </summary>
public interface IMachineIdentitySource
{
    /// <summary>The Windows <c>MachineGuid</c>, or <see langword="null"/> when unknown (another OS, unreadable).</summary>
    string? MachineGuid { get; }

    /// <summary>MACs (<c>AA:BB:CC:DD:EE:FF</c>) of the physical adapters, up or down, by <see cref="MachineIdentity.IsIdentityMac"/>; sorted.</summary>
    IReadOnlyList<string> PhysicalMacs();
}

/// <summary>Which adapters name the machine (D-110).</summary>
public static class MachineIdentity
{
    /// <summary>The most MACs sent to the server.</summary>
    public const int MaxMacs = 8;

    private static readonly string[] VirtualFragments =
    [
        "virtual", "vpn", "tap-", "tap adapter", "tunnel", "hyper-v", "vmware", "virtualbox", "loopback", "bluetooth", "radmin", "zerotier",
        "hamachi", "wireguard", "wintun", "openvpn", "npcap", "tailscale", "wan miniport", "teredo", "isatap", "pseudo",
    ];

    /// <summary>
    /// True for the MAC of a network card inside the PC: six bytes, universally administered (a locally administered one is a
    /// virtual adapter's or Windows' random Wi-Fi address), not multicast, not all zeros, and no virtual/VPN adapter by its
    /// description. A clone keeps the image's virtual adapters with their MACs, so those must not name the machine.
    /// </summary>
    public static bool IsIdentityMac(byte[] mac, string? description)
    {
        ArgumentNullException.ThrowIfNull(mac);
        if (mac.Length != 6 || (mac[0] & 0x03) != 0 || Array.TrueForAll(mac, b => b == 0))
        {
            return false;
        }

        var text = description ?? string.Empty;
        return !Array.Exists(VirtualFragments, f => text.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The identity MACs of the adapters this process sees (any OS), formatted <c>AA:BB:CC:DD:EE:FF</c>, sorted, at most <see cref="MaxMacs"/>.</summary>
    public static IReadOnlyList<string> LocalPhysicalMacs()
    {
        var macs = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211))
                {
                    continue;
                }

                var bytes = adapter.GetPhysicalAddress().GetAddressBytes();
                if (IsIdentityMac(bytes, adapter.Description))
                {
                    macs.Add(BitConverter.ToString(bytes).Replace('-', ':'));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // No adapter information: no MACs.
        }

        return macs.Take(MaxMacs).ToList();
    }
}

/// <summary>Platform-neutral source: machine name plus the lowest physical MAC of an operational Ethernet/Wi-Fi adapter.</summary>
public sealed class BasicHardwareIdSource : IHardwareIdSource, IMachineIdentitySource
{
    /// <inheritdoc />
    public string? MachineGuid => null;

    /// <inheritdoc />
    public IReadOnlyList<string> PhysicalMacs() => MachineIdentity.LocalPhysicalMacs();

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetComponentsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var components = new List<string> { "host:" + Environment.MachineName };
        var macs = new List<string>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                    || adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var mac = adapter.GetPhysicalAddress().ToString();
                if (mac.Length == 12 && !string.Equals(mac, "000000000000", StringComparison.Ordinal))
                {
                    macs.Add(mac);
                }
            }
        }
        catch (NetworkInformationException)
        {
            // No adapter information available; the machine name alone triggers the persistent fallback.
        }

        if (macs.Count > 0)
        {
            macs.Sort(StringComparer.Ordinal);
            components.Add("mac:" + macs[0]);
        }

        return Task.FromResult<IReadOnlyList<string>>(components);
    }
}

/// <summary>
/// Stable hardware id (ARCHITECTURE.md §6.1 step 4): SHA-256 over the normalized components joined with <c>|</c>,
/// as 64 lower-case hex characters. When fewer than <see cref="MinComponents"/> usable components exist (VMs, OEM
/// placeholders) a random GUID persisted next to the secrets is mixed in so the id stays stable across restarts.
/// The value is computed once and cached; a failed computation is retried on the next call.
/// <para>
/// With an identity file (<c>secure\hwid.json</c>, D-110) the first id computed is kept: any component that went into it
/// can be missing at one boot (a WMI query timing out while Windows starts, the route to the server taking another
/// adapter) and change it, and before D-110 the server then saw a new PC — «два ПК с номером 17». The file also keeps
/// hashed markers of the machine (SMBIOS UUID, board and disk serial, the MACs of the physical adapters); the kept id is
/// used while any of them is seen again. When none is (an image cloned without <c>prepare-image</c>, which deletes the
/// file), the id is computed anew and <see cref="ForeignIdentityDiscarded"/> tells the agent to drop the credentials it
/// found too. A NIC swap on its own keeps the id (the board's markers remain).
/// </para>
/// </summary>
public sealed class Hwid
{
    /// <summary>Minimum usable components before the persistent fallback is used.</summary>
    public const int MinComponents = 2;

    private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
    {
        "NONE", "NA", "OEM", "UNKNOWN", "DEFAULT", "DEFAULTSTRING", "TOBEFILLEDBYOEM", "TOBEFILLEDBYODM",
        "SYSTEMSERIALNUMBER", "SERIALNUMBER", "BASEBOARDSERIALNUMBER", "CHASSISSERIALNUMBER", "NOTSPECIFIED",
        "NOTAPPLICABLE", "NOTAVAILABLE", "INVALID", "EMPTY", "NULL", "0123456789", "123456789", "STANDARD",
    };

    /// <summary>Component prefixes whose values belong to one physical machine (not a CPU model's id, not the Windows name).</summary>
    private static readonly string[] MarkerPrefixes = ["UUID", "BOARD", "DISK", "MAC"];

    private const int MaxMarkers = 32;

    private static readonly JsonSerializerOptions IdentityJson = new(JsonSerializerDefaults.Web);

    private readonly IHardwareIdSource _source;
    private readonly string _fallbackFilePath;
    private readonly string? _identityFilePath;
    private readonly ILogger<Hwid> _logger;
    private readonly object _gate = new();
    private Task<string>? _task;

    /// <summary>Creates the provider.</summary>
    /// <param name="source">Raw component source.</param>
    /// <param name="fallbackFilePath">File holding the persistent random fallback (<c>secure\hwid.fallback</c>).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="identityFilePath">File keeping the id once computed (<c>secure\hwid.json</c>, D-110); <see langword="null"/>: computed at every start.</param>
    public Hwid(IHardwareIdSource source, string fallbackFilePath, ILogger<Hwid>? logger = null, string? identityFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(fallbackFilePath);
        _source = source;
        _fallbackFilePath = fallbackFilePath;
        _identityFilePath = string.IsNullOrEmpty(identityFilePath) ? null : identityFilePath;
        _logger = logger ?? NullLogger<Hwid>.Instance;
    }

    /// <summary>
    /// True once the id was computed and the identity file held the id of another machine (no marker in common, D-110): the
    /// disk was cloned with that PC's identity, and the agent tokens and the PC id found with it are that PC's.
    /// </summary>
    public bool ForeignIdentityDiscarded { get; private set; }

    /// <summary>Returns the cached hardware id, computing it on first use.</summary>
    public Task<string> GetAsync(CancellationToken cancellationToken)
    {
        Task<string> task;
        lock (_gate)
        {
            if (_task is null || _task.IsFaulted || _task.IsCanceled)
            {
                _task = ComputeAsync();
            }

            task = _task;
        }

        return task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// What a log may carry of a hardware id: its first 8 characters. The log folder is readable by the kiosk user, and the
    /// full id with the club key names the PC to the server (D-78).
    /// </summary>
    public static string LogPrefix(string hwid)
    {
        ArgumentNullException.ThrowIfNull(hwid);
        return hwid.Length <= 8 ? hwid : hwid[..8];
    }

    /// <summary>
    /// Deterministic hash of <paramref name="components"/>: each is normalized with <see cref="Normalize"/>, unusable
    /// ones dropped, the rest joined with <c>|</c> in order and hashed with SHA-256 (64 lower-case hex chars).
    /// </summary>
    public static string Compute(IReadOnlyList<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        var usable = new List<string>(components.Count);
        foreach (var component in components)
        {
            if (Normalize(component) is { } normalized)
            {
                usable.Add(normalized);
            }
        }

        if (usable.Count == 0)
        {
            throw new ArgumentException("No usable hardware id components", nameof(components));
        }

        return Signing.Sha256Hex(Encoding.UTF8.GetBytes(string.Join('|', usable)));
    }

    /// <summary>
    /// Upper-cases and strips everything but ASCII letters and digits; returns <see langword="null"/> for empty values,
    /// OEM placeholders (<c>To be filled by O.E.M.</c>, <c>Default string</c>, …) and single-character runs (<c>0000…</c>).
    /// </summary>
    public static string? Normalize(string? component)
    {
        if (string.IsNullOrWhiteSpace(component))
        {
            return null;
        }

        var builder = new StringBuilder(component.Length);
        foreach (var c in component)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        if (builder.Length == 0)
        {
            return null;
        }

        var normalized = builder.ToString();
        if (Placeholders.Contains(normalized))
        {
            return null;
        }

        var first = normalized[0];
        var uniform = true;
        foreach (var c in normalized)
        {
            if (c != first)
            {
                uniform = false;
                break;
            }
        }

        return uniform ? null : normalized;
    }

    /// <summary><see langword="true"/> when <paramref name="component"/> survives <see cref="Normalize"/>.</summary>
    public static bool IsUsable(string? component) => Normalize(component) is not null;

    private async Task<string> ComputeAsync()
    {
        var raw = await _source.GetComponentsAsync(CancellationToken.None).ConfigureAwait(false);
        var usable = new List<string>(raw.Count);
        foreach (var component in raw)
        {
            if (Normalize(component) is { } normalized)
            {
                usable.Add(normalized);
            }
        }

        if (usable.Count < MinComponents)
        {
            _logger.LogWarning("Only {Count} usable hardware id component(s); mixing in the persistent fallback {Path}", usable.Count, _fallbackFilePath);
            usable.Insert(0, "FALLBACK" + await LoadOrCreateFallbackAsync().ConfigureAwait(false));
        }

        var hwid = Compute(usable);
        _logger.LogInformation("Hardware id computed from {Count} component(s)", usable.Count);
        return _identityFilePath is null ? hwid : await KeepAsync(_identityFilePath, hwid, Markers(raw)).ConfigureAwait(false);
    }

    /// <summary>
    /// Hashed markers of the machine (D-110): the normalized UUID, board, disk and MAC components and the MACs of every
    /// physical adapter (<see cref="IMachineIdentitySource"/>), each SHA-256 hex.
    /// </summary>
    private List<string> Markers(IReadOnlyList<string> raw)
    {
        var values = new List<string>(raw);
        if (_source is IMachineIdentitySource identity)
        {
            try
            {
                values.AddRange(identity.PhysicalMacs().Select(m => "mac:" + m));
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or PlatformNotSupportedException)
            {
                _logger.LogWarning(ex, "Could not list the network adapters for the hardware id markers");
            }
        }

        var markers = new List<string>();
        foreach (var value in values)
        {
            if (Normalize(value) is { } normalized && normalized.Length > 4 && Array.Exists(MarkerPrefixes, p => normalized.StartsWith(p, StringComparison.Ordinal)))
            {
                var hash = Signing.Sha256Hex(Encoding.UTF8.GetBytes(normalized));
                if (!markers.Contains(hash, StringComparer.Ordinal))
                {
                    markers.Add(hash);
                }
            }
        }

        return markers;
    }

    private async Task<string> KeepAsync(string path, string computed, List<string> markers)
    {
        var stored = await ReadIdentityAsync(path).ConfigureAwait(false);
        if (stored is not null)
        {
            if (markers.Count == 0 || stored.Markers.Intersect(markers, StringComparer.Ordinal).Any())
            {
                if (!string.Equals(stored.Hwid, computed, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "Hardware id read now ({Computed}) differs from the kept one ({Kept}) of the same machine; the kept one stays",
                        LogPrefix(computed), LogPrefix(stored.Hwid));
                }

                var merged = stored.Markers.Concat(markers).Distinct(StringComparer.Ordinal).Take(MaxMarkers).ToList();
                if (merged.Count != stored.Markers.Count)
                {
                    await WriteIdentityAsync(path, new HwidIdentity(stored.Hwid, merged)).ConfigureAwait(false);
                }

                return stored.Hwid;
            }

            ForeignIdentityDiscarded = true;
            _logger.LogWarning(
                "The kept hardware id {Kept} belongs to another machine (no marker in common: a disk cloned without prepare-image?); using {Computed}",
                LogPrefix(stored.Hwid), LogPrefix(computed));
        }

        await WriteIdentityAsync(path, new HwidIdentity(computed, markers.Take(MaxMarkers).ToList())).ConfigureAwait(false);
        return computed;
    }

    private async Task<HwidIdentity?> ReadIdentityAsync(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var identity = JsonSerializer.Deserialize<HwidIdentity>(await File.ReadAllTextAsync(path).ConfigureAwait(false), IdentityJson);
            return identity is { Hwid: { Length: 64 } kept, Markers: not null } && kept.All(char.IsAsciiHexDigitLower) ? identity : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "The kept hardware id at {Path} is unreadable; computing it anew", path);
            return null;
        }
    }

    private async Task WriteIdentityAsync(string path, HwidIdentity identity)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(identity, IdentityJson)).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the id computed now is used, and the next start tries again.
            _logger.LogWarning(ex, "Could not keep the hardware id at {Path}", path);
        }
    }

    /// <summary>The kept id and the machine's hashed markers (<c>secure\hwid.json</c>).</summary>
    private sealed record HwidIdentity(string Hwid, List<string> Markers);

    private async Task<string> LoadOrCreateFallbackAsync()
    {
        if (File.Exists(_fallbackFilePath))
        {
            var existing = (await File.ReadAllTextAsync(_fallbackFilePath).ConfigureAwait(false)).Trim();
            if (Guid.TryParse(existing, out var parsed))
            {
                return parsed.ToString("N");
            }
        }

        var directory = Path.GetDirectoryName(_fallbackFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var created = new Guid(RandomNumberGenerator.GetBytes(16));
        await File.WriteAllTextAsync(_fallbackFilePath, created.ToString("D")).ConfigureAwait(false);
        return created.ToString("N");
    }
}
