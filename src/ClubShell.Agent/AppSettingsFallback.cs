using ClubShell.Agent.Storage;
using Microsoft.Extensions.Configuration.Json;
using Serilog;

namespace ClubShell.Agent;

/// <summary>
/// D-124: a damaged <c>appsettings.json</c> never stops the Agent. Until 1.0.34 the host threw
/// <c>InvalidDataException: Failed to load configuration from file '…\appsettings.json'</c> (<c>'0x00' is an invalid start of a
/// value</c>) before the logger existed when a power cut had zeroed the file, the service never started and the PC stayed
/// offline for days (SHELL_CHANGES 98). Now the built-in copy of <c>appsettings.json</c> is the lowest configuration layer,
/// and a file that does not load is skipped with a warning (<see cref="ShippedFiles"/> then writes it back).
/// </summary>
public static class AppSettingsFallback
{
    /// <summary>Puts the built-in defaults first and makes every JSON file source skip a file that does not load.</summary>
    public static void Apply(IConfigurationBuilder configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (IConfigurationSource source in configuration.Sources)
        {
            if (source is JsonConfigurationSource json)
            {
                json.OnLoadException = static context =>
                {
                    Log.Warning(
                        "Configuration file {Path} is damaged and was skipped; the built-in defaults apply: {Error}",
                        context.Provider.Source.Path,
                        context.Exception.GetBaseException().Message);
                    context.Ignore = true;
                };
            }
        }

        if (ShippedFiles.ReadResource(ShippedFiles.AppSettingsResource) is { } builtIn)
        {
            configuration.Sources.Insert(0, new JsonStreamConfigurationSource { Stream = new MemoryStream(builtIn, writable: false) });
        }
    }
}
