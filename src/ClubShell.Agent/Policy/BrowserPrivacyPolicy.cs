using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClubShell.Agent.Policy;

/// <summary>Kind of a registry value the browser policy writer reads or restores.</summary>
public enum PolicyValueKind
{
    /// <summary><c>REG_DWORD</c>.</summary>
    DWord,

    /// <summary><c>REG_QWORD</c>.</summary>
    QWord,

    /// <summary><c>REG_SZ</c>.</summary>
    String,
}

/// <summary>A registry value as the writer sees it.</summary>
public sealed record PolicyValue(PolicyValueKind Kind, long Number = 0, string? Text = null)
{
    /// <summary>A <c>REG_DWORD</c>.</summary>
    public static PolicyValue Dword(int value) => new(PolicyValueKind.DWord, value);

    /// <summary><see langword="true"/> for a <c>REG_DWORD</c> holding <paramref name="value"/>.</summary>
    public bool IsDword(int value) => Kind == PolicyValueKind.DWord && Number == value;
}

/// <summary>
/// The registry under <c>HKLM</c> (64-bit view), abstracted so the writer is testable: <see cref="RegistryPolicyValueStore"/>
/// on Windows, an in-memory dictionary in the tests. Keys are relative to <c>HKLM</c>.
/// </summary>
public interface IPolicyValueStore
{
    /// <summary>The value, or <see langword="null"/> when it (or its key) does not exist or has a kind the writer does not handle.</summary>
    PolicyValue? Get(string key, string name);

    /// <summary>Every value name under <paramref name="key"/> (empty when the key does not exist).</summary>
    IReadOnlyList<string> Names(string key);

    /// <summary>Writes the value, creating the key.</summary>
    void Set(string key, string name, PolicyValue value);

    /// <summary>Deletes the value (no-op when missing).</summary>
    void Delete(string key, string name);

    /// <summary>Deletes <paramref name="key"/> when it has neither values nor subkeys; <see langword="true"/> when it did.</summary>
    bool DeleteKeyIfEmpty(string key);
}

/// <summary>One enterprise policy value the Agent writes for a browser.</summary>
/// <param name="Browser">For the log and the report.</param>
/// <param name="Key">Policy key under <c>HKLM</c>.</param>
/// <param name="Name">Policy name (Chromium policy list).</param>
/// <param name="Value">Its <c>REG_DWORD</c>.</param>
public sealed record BrowserPolicyRule(string Browser, string Key, string Name, int Value);

/// <summary>What one <see cref="BrowserPolicyWriter.Apply"/> did.</summary>
/// <param name="Written">Values written now (missing, or changed by someone since).</param>
/// <param name="Restored">Values given back to what was there before the Agent (or deleted) after the switch went off.</param>
/// <param name="Left">Values the Agent no longer owns and left as they are: someone else changed them after it.</param>
public sealed record BrowserPolicyResult(int Written, int Restored, int Left);

/// <summary>
/// D-112: browsers always private. Writes <see cref="Rules"/> (Chrome <c>IncognitoModeAvailability = 2</c>, Edge
/// <c>InPrivateModeAvailability = 2</c>, Yandex Browser <c>IncognitoModeAvailability = 2</c>, and around them no
/// browser sign-in, no sync, no password manager, no new profiles, ephemeral profiles), wherever the browser is started
/// from: the catalogue, a game launcher opening a link, a file association.
/// <para>
/// It only ever undoes its own writes. A ledger under <see cref="LedgerKey"/> keeps, per value it wrote, what it wrote
/// and what was there before; off, each value that still holds what the Agent wrote gets the previous value back (or is
/// deleted), a value someone changed since is left alone. A value that already held the wanted data before the Agent
/// (a club's own GPO, say) is not the Agent's and is never removed. While on, a value someone changed is written back
/// (the owner wants it "везде и всегда"); the ledger keeps the value from before the Agent.
/// </para>
/// </summary>
public sealed class BrowserPolicyWriter
{
    /// <summary>Ledger of the Agent's own writes (value name = <c>key|name</c>, data = <see cref="LedgerEntry"/> as JSON).</summary>
    public const string LedgerKey = @"SOFTWARE\ClubShell\BrowserPolicy";

    /// <summary>Chrome's policy key.</summary>
    public const string ChromeKey = @"SOFTWARE\Policies\Google\Chrome";

    /// <summary>Edge's policy key.</summary>
    public const string EdgeKey = @"SOFTWARE\Policies\Microsoft\Edge";

    /// <summary>Yandex Browser's policy key (it reads the Chromium policies there).</summary>
    public const string YandexKey = @"SOFTWARE\Policies\YandexBrowser";

    /// <summary>The values written while the switch is on.</summary>
    public static readonly IReadOnlyList<BrowserPolicyRule> Rules =
    [
        // Incognito forced: every window is incognito, nothing stays after the browser closes.
        new("Chrome", ChromeKey, "IncognitoModeAvailability", 2),
        // Should incognito ever be bypassed, the profile is still deleted at exit.
        new("Chrome", ChromeKey, "ForceEphemeralProfiles", 1),
        new("Chrome", ChromeKey, "BrowserSignin", 0),
        new("Chrome", ChromeKey, "SyncDisabled", 1),
        new("Chrome", ChromeKey, "PasswordManagerEnabled", 0),
        new("Chrome", ChromeKey, "BrowserAddPersonEnabled", 0),
        new("Chrome", ChromeKey, "BrowserGuestModeEnabled", 0),
        new("Edge", EdgeKey, "InPrivateModeAvailability", 2),
        new("Edge", EdgeKey, "ForceEphemeralProfiles", 1),
        new("Edge", EdgeKey, "BrowserSignin", 0),
        new("Edge", EdgeKey, "SyncDisabled", 1),
        new("Edge", EdgeKey, "PasswordManagerEnabled", 0),
        new("Edge", EdgeKey, "BrowserAddProfileEnabled", 0),
        new("Edge", EdgeKey, "BrowserGuestModeEnabled", 0),
        new("Yandex", YandexKey, "IncognitoModeAvailability", 2),
        new("Yandex", YandexKey, "PasswordManagerEnabled", 0),
        new("Yandex", YandexKey, "SyncDisabled", 1),
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly IPolicyValueStore _store;
    private readonly IReadOnlyList<BrowserPolicyRule> _rules;

    /// <summary>Creates the writer over <paramref name="store"/>; <paramref name="rules"/> defaults to <see cref="Rules"/>.</summary>
    public BrowserPolicyWriter(IPolicyValueStore store, IReadOnlyList<BrowserPolicyRule>? rules = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _rules = rules ?? Rules;
    }

    /// <summary>The ledger's record of one value: what the Agent wrote and what was there before it.</summary>
    public sealed record LedgerEntry(int Wrote, PolicyValue? Prior);

    /// <summary>Ledger value name of a policy value.</summary>
    public static string LedgerName(string key, string name) => $"{key}|{name}";

    /// <summary>
    /// On: writes every rule whose value is missing or different (recording the previous value the first time), and
    /// gives back the values of rules this build no longer has. Off: gives back everything in the ledger.
    /// </summary>
    public BrowserPolicyResult Apply(bool enabled)
    {
        int written = 0, restored = 0, left = 0;
        var wanted = enabled ? _rules.ToDictionary(r => LedgerName(r.Key, r.Name), StringComparer.OrdinalIgnoreCase) : [];
        foreach (BrowserPolicyRule rule in enabled ? _rules : [])
        {
            string ledgerName = LedgerName(rule.Key, rule.Name);
            PolicyValue? current = _store.Get(rule.Key, rule.Name);
            LedgerEntry? entry = ReadEntry(ledgerName);
            if (current is not null && current.IsDword(rule.Value))
            {
                if (entry is not null && entry.Wrote != rule.Value)
                {
                    WriteEntry(ledgerName, entry with { Wrote = rule.Value });
                }

                continue;
            }

            WriteEntry(ledgerName, entry is null ? new LedgerEntry(rule.Value, current) : entry with { Wrote = rule.Value });
            _store.Set(rule.Key, rule.Name, PolicyValue.Dword(rule.Value));
            written++;
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string ledgerName in _store.Names(LedgerKey))
        {
            if (wanted.ContainsKey(ledgerName) || ledgerName.Split('|') is not [var key, var name])
            {
                continue;
            }

            keys.Add(key);
            LedgerEntry? entry = ReadEntry(ledgerName);
            PolicyValue? current = _store.Get(key, name);
            if (entry is not null && current is not null && current.IsDword(entry.Wrote))
            {
                if (entry.Prior is { } prior)
                {
                    _store.Set(key, name, prior);
                }
                else
                {
                    _store.Delete(key, name);
                }

                restored++;
            }
            else
            {
                left++;
            }

            _store.Delete(LedgerKey, ledgerName);
        }

        foreach (string key in keys)
        {
            // Only an empty key goes, and its parents up to (not including) SOFTWARE\Policies: Google\Chrome → Google.
            for (string? k = key; k is not null && k.Length > @"SOFTWARE\Policies".Length && _store.DeleteKeyIfEmpty(k); k = Parent(k))
            {
            }
        }

        if (!enabled)
        {
            _store.DeleteKeyIfEmpty(LedgerKey);
        }

        return new BrowserPolicyResult(written, restored, left);
    }

    private static string? Parent(string key)
    {
        int slash = key.LastIndexOf('\\');
        return slash > 0 ? key[..slash] : null;
    }

    private LedgerEntry? ReadEntry(string ledgerName)
    {
        if (_store.Get(LedgerKey, ledgerName) is not { Kind: PolicyValueKind.String, Text: { } text })
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LedgerEntry>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteEntry(string ledgerName, LedgerEntry entry) =>
        _store.Set(LedgerKey, ledgerName, new PolicyValue(PolicyValueKind.String, Text: JsonSerializer.Serialize(entry, Json)));
}

/// <summary>The private-window switch of a browser started from the catalogue (D-112), on top of the policies.</summary>
public static class BrowserLaunchArgs
{
    /// <summary>
    /// <paramref name="args"/> with the browser's private switch in front when <paramref name="exePath"/> is Chrome
    /// (<c>--incognito</c>), Edge (<c>--inprivate</c>) or Yandex Browser (<c>--incognito</c>) and it is not there yet;
    /// unchanged otherwise.
    /// </summary>
    public static string? WithPrivateWindow(string exePath, string? args)
    {
        string? flag = PrivateFlagOf(exePath);
        if (flag is null)
        {
            return args;
        }

        string current = args?.Trim() ?? "";
        if (current.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase)))
        {
            return args;
        }

        return current.Length == 0 ? flag : $"{flag} {current}";
    }

    /// <summary>The private switch of a known browser executable, else <see langword="null"/>.</summary>
    public static string? PrivateFlagOf(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        string path = exePath.Replace('/', '\\');
        string file = Path.GetFileName(path.TrimEnd('\\').Split('\\')[^1]).ToLowerInvariant();
        return file switch
        {
            "chrome.exe" => "--incognito",
            "msedge.exe" => "--inprivate",
            // Yandex Browser's exe is plain browser.exe, under …\Yandex\YandexBrowser\Application.
            "browser.exe" when path.Contains(@"\Yandex", StringComparison.OrdinalIgnoreCase) => "--incognito",
            _ => null,
        };
    }
}
