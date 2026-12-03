using System.Text.Json;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Storage;

/// <summary>
/// D-124: puts back what the MSI installed when a power cut zeroed it (SHELL_CHANGES 98: <c>appsettings.json</c>,
/// <c>themes\default.json</c>, <c>light.json</c>, <c>neon.json</c> as zero bytes of the right length). The same files are built
/// into the Agent (resources <c>config/…</c> and <c>appsettings.json</c>, ClubShell.Agent.csproj), so at every start:
/// <list type="bullet">
/// <item>each built-in theme in <c>ProgramData\ClubShell\themes</c> that is missing or does not parse is written back
/// (the damaged one moved to <c>&lt;name&gt;.corrupt-&lt;time&gt;</c>) — the Shell only reads that folder;</item>
/// <item>a damaged <c>appsettings.json</c> or <c>config\*.json</c> next to the Agent is written back the same way (the Agent
/// itself already ran on the built-in copies, see <c>Program.cs</c>, <c>SettingsLoader</c>, <c>PolicyStore</c>);</item>
/// <item>a damaged <c>update-public.pem</c> is only reported: the key is not built in, an MSI repair
/// (<c>tools\scripts\recover-agent.ps1</c>) brings it back.</item>
/// </list>
/// </summary>
public sealed class ShippedFiles : IHostedService
{
    /// <summary>Prefix of the built-in copies of <c>config\</c>.</summary>
    public const string ConfigResourcePrefix = "config/";

    /// <summary>Prefix of the built-in themes.</summary>
    public const string ThemeResourcePrefix = "config/themes/";

    /// <summary>Resource name of the built-in <c>appsettings.json</c>.</summary>
    public const string AppSettingsResource = "appsettings.json";

    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<ShippedFiles> _logger;

    /// <summary>Creates the check.</summary>
    public ShippedFiles(IOptionsMonitor<AgentSettings> settings, ILogger<ShippedFiles> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _logger = logger;
    }

    /// <summary>The Agent's install folder (where <c>appsettings.json</c> and <c>config\</c> are).</summary>
    public string AgentDirectory { get; set; } = AppContext.BaseDirectory;

    /// <summary>Reads a built-in copy; <see langword="null"/> when there is none of that name.</summary>
    public static byte[]? ReadResource(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        using Stream? stream = typeof(ShippedFiles).Assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Names of the built-in themes (<c>default</c>, <c>light</c>, <c>neon</c>).</summary>
    public static IReadOnlyList<string> BuiltInThemes() =>
        typeof(ShippedFiles).Assembly.GetManifestResourceNames()
            .Where(static n => n.StartsWith(ThemeResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(static n => Path.GetFileNameWithoutExtension(n))
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary><see langword="true"/> when <paramref name="bytes"/> is a JSON document (comments and trailing commas allowed).</summary>
    public static bool IsUsableJson(ReadOnlySpan<byte> bytes)
    {
        if (StateFile.LooksDamaged(bytes))
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            using var document = JsonDocument.ParseValue(ref reader);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Runs the checks; returns the paths written back.</summary>
    public IReadOnlyList<string> Repair()
    {
        var restored = new List<string>();
        var themes = _settings.CurrentValue.ThemesDir;
        foreach (var theme in BuiltInThemes())
        {
            RestoreIfDamaged(Path.Combine(themes, theme + ".json"), ThemeResourcePrefix + theme + ".json", restoreMissing: true, restored);
        }

        RestoreIfDamaged(Path.Combine(AgentDirectory, "appsettings.json"), AppSettingsResource, restoreMissing: false, restored);
        foreach (var name in typeof(ShippedFiles).Assembly.GetManifestResourceNames()
                     .Where(static n => n.StartsWith(ConfigResourcePrefix, StringComparison.Ordinal) && !n.StartsWith(ThemeResourcePrefix, StringComparison.Ordinal)))
        {
            RestoreIfDamaged(Path.Combine(AgentDirectory, "config", name[ConfigResourcePrefix.Length..]), name, restoreMissing: false, restored);
        }

        var key = _settings.CurrentValue.Updates.PublicKeyPath;
        try
        {
            if (!string.IsNullOrEmpty(key) && File.Exists(key) && StateFile.LooksDamaged(File.ReadAllBytes(key)))
            {
                _logger.LogError("The update signing key {Path} is damaged (zero bytes): updates are refused until it is repaired (msiexec /fvamus, tools\\scripts\\recover-agent.ps1)", key);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Update signing key {Path} not checked", key);
        }

        return restored;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var restored = Repair();
            if (restored.Count > 0)
            {
                _logger.LogWarning("Shipped files written back from the built-in copies: {Files}", string.Join(", ", restored));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Checking the shipped files failed");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void RestoreIfDamaged(string path, string resource, bool restoreMissing, List<string> restored)
    {
        try
        {
            bool exists = File.Exists(path);
            if (exists)
            {
                if (IsUsableJson(File.ReadAllBytes(path)))
                {
                    return;
                }
            }
            else if (!restoreMissing)
            {
                return;
            }

            if (ReadResource(resource) is not { } content)
            {
                return;
            }

            if (exists)
            {
                _ = StateFile.Quarantine(path, "not JSON (zero bytes or truncated)", _logger);
            }

            AtomicFile.WriteAllBytes(path, content);
            restored.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Shipped file {Path} could not be checked or written back", path);
        }
    }
}
