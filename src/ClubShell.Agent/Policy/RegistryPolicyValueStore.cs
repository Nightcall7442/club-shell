using System.Runtime.Versioning;

using Microsoft.Win32;

namespace ClubShell.Agent.Policy;

/// <summary><see cref="IPolicyValueStore"/> over <c>HKLM</c>, 64-bit view (the browsers read their policies there; the Agent runs as LocalSystem).</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryPolicyValueStore : IPolicyValueStore
{
    private static RegistryKey Root() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    /// <inheritdoc />
    public PolicyValue? Get(string key, string name)
    {
        using RegistryKey root = Root();
        using RegistryKey? k = root.OpenSubKey(key, writable: false);
        if (k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } data)
        {
            return null;
        }

        return k.GetValueKind(name) switch
        {
            RegistryValueKind.DWord => new PolicyValue(PolicyValueKind.DWord, Convert.ToInt32(data, System.Globalization.CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => new PolicyValue(PolicyValueKind.QWord, Convert.ToInt64(data, System.Globalization.CultureInfo.InvariantCulture)),
            RegistryValueKind.String => new PolicyValue(PolicyValueKind.String, Text: data as string),
            _ => null,
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Names(string key)
    {
        using RegistryKey root = Root();
        using RegistryKey? k = root.OpenSubKey(key, writable: false);
        return k?.GetValueNames() ?? [];
    }

    /// <inheritdoc />
    public void Set(string key, string name, PolicyValue value)
    {
        using RegistryKey root = Root();
        using RegistryKey k = root.CreateSubKey(key, writable: true);
        switch (value.Kind)
        {
            case PolicyValueKind.DWord:
                k.SetValue(name, unchecked((int)value.Number), RegistryValueKind.DWord);
                break;
            case PolicyValueKind.QWord:
                k.SetValue(name, value.Number, RegistryValueKind.QWord);
                break;
            default:
                k.SetValue(name, value.Text ?? "", RegistryValueKind.String);
                break;
        }
    }

    /// <inheritdoc />
    public void Delete(string key, string name)
    {
        using RegistryKey root = Root();
        using RegistryKey? k = root.OpenSubKey(key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    /// <inheritdoc />
    public bool DeleteKeyIfEmpty(string key)
    {
        using RegistryKey root = Root();
        using (RegistryKey? k = root.OpenSubKey(key, writable: false))
        {
            if (k is null || k.ValueCount > 0 || k.SubKeyCount > 0)
            {
                return false;
            }
        }

        root.DeleteSubKey(key, throwOnMissingSubKey: false);
        return true;
    }
}
