using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace ClubShell.Agent.Policy;

/// <summary>An NVIDIA driver call failed (the NvAPI status in the message).</summary>
public sealed class GpuSettingsException(string message) : Exception(message);

/// <summary>
/// NVIDIA's driver settings database (DRS: «Управление параметрами 3D», every program profile), exported to and imported
/// from a file. Replaced in tests.
/// </summary>
public interface INvidiaDrs
{
    /// <summary>The NVIDIA driver's API is present (<c>nvapi64.dll</c>) and starts.</summary>
    bool IsAvailable();

    /// <summary>Writes the whole settings database to <paramref name="path"/> (<c>NvAPI_DRS_SaveSettingsToFile</c>).</summary>
    void Export(string path);

    /// <summary>Replaces the settings database with <paramref name="path"/> and saves it (<c>LoadSettingsFromFile</c> + <c>SaveSettings</c>).</summary>
    void Import(string path);
}

/// <summary>One registry value of the display settings baseline.</summary>
/// <param name="Key">Path under <c>HKLM</c>.</param>
/// <param name="Name">Value name.</param>
/// <param name="Kind"><see cref="RegistryValueKind"/> name (<c>DWord</c>, <c>Binary</c>).</param>
/// <param name="Data">Base64 of the raw value.</param>
public sealed record DisplaySetting(string Key, string Name, string Kind, string Data);

/// <summary>The display scaling values the NVIDIA panel's «Регулировка размера и положения рабочего стола» leaves in the registry. Replaced in tests.</summary>
public interface IDisplayScalingRegistry
{
    /// <summary>Every scaling value now.</summary>
    IReadOnlyList<DisplaySetting> Read();

    /// <summary>Writes <paramref name="setting"/> back when its key still exists (a monitor that is gone is skipped); <see langword="true"/> when written.</summary>
    bool Write(DisplaySetting setting);
}

/// <summary>The club's GPU settings baseline (<c>ProgramData\ClubShell\gpu-baseline\baseline.json</c>).</summary>
/// <param name="Version">Format version.</param>
/// <param name="CapturedAt">When it was taken.</param>
/// <param name="Source"><c>admin</c> (the menu's button) or <c>firstStart</c> (taken by itself when there was none).</param>
/// <param name="DrsSha256">SHA-256 of the exported DRS file next to it, or <see langword="null"/> when DRS was unavailable.</param>
/// <param name="Display">The display scaling values.</param>
public sealed record GpuBaselineFile(int Version, DateTimeOffset CapturedAt, string Source, string? DrsSha256, IReadOnlyList<DisplaySetting> Display);

/// <summary>What <see cref="GpuBaselineService.RestoreIfChangedAsync"/> did.</summary>
/// <param name="Captured">There was no baseline: the current state became it.</param>
/// <param name="DrsRestored">The DRS database differed and was put back.</param>
/// <param name="DisplayRestored">Display values that differed and were put back.</param>
public sealed record GpuRestoreResult(bool Captured, bool DrsRestored, IReadOnlyList<string> DisplayRestored);

/// <summary>
/// D-127: players may change NVIDIA's settings in the panel; the club's settings come back after a reboot. The
/// administrator saves them as the PC's standard («Сохранить настройки видеокарты как стандарт ПК», <c>sys.saveGpuBaseline</c>);
/// a PC without one takes its state at the first Agent start as the baseline. At the first Agent start after every boot —
/// never while a session is open, it waits for the end — what differs from the baseline is put back: the DRS database
/// (NvAPI, exported and compared by hash) and the display scaling values (<see cref="IDisplayScalingRegistry"/>). A
/// diskless PC whose C: comes back from the image every boot finds it equal and does nothing. AMD and Intel settings have
/// no documented way to be read and put back, so they are not rolled back (<see cref="GpuPanelSettings.OtherVendorsForPlayers"/>).
/// </summary>
public sealed class GpuBaselineService : IDisposable
{
    /// <summary>Format version of <see cref="GpuBaselineFile"/>.</summary>
    public const int FormatVersion = 1;

    /// <summary>The baseline description.</summary>
    public const string BaselineFileName = "baseline.json";

    /// <summary>The exported DRS database.</summary>
    public const string DrsFileName = "drs-baseline.nvdrs";

    /// <summary>The boot the rollback last ran in.</summary>
    public const string BootFileName = "last-boot.json";

    /// <summary>Two starts whose boot times differ by less than this are the same boot (the clock and the tick count drift).</summary>
    public static readonly TimeSpan SameBootTolerance = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly INvidiaDrs _drs;
    private readonly IDisplayScalingRegistry _display;
    private readonly string _directory;
    private readonly IClock _clock;
    private readonly ILogger<GpuBaselineService> _logger;
    private readonly Func<TimeSpan> _uptime;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the service over <paramref name="directory"/> (<c>ProgramData\ClubShell\gpu-baseline</c>).</summary>
    public GpuBaselineService(INvidiaDrs drs, IDisplayScalingRegistry display, string directory, IClock clock, ILogger<GpuBaselineService> logger, Func<TimeSpan>? uptime = null)
    {
        ArgumentNullException.ThrowIfNull(drs);
        ArgumentNullException.ThrowIfNull(display);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _drs = drs;
        _display = display;
        _directory = directory;
        _clock = clock;
        _logger = logger;
        _uptime = uptime ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    /// <summary>Default directory: <c>%ProgramData%\ClubShell\gpu-baseline</c>.</summary>
    public static string DefaultDirectory => Path.Combine(ClubShellPaths.ProgramData, "gpu-baseline");

    private string BaselinePath => Path.Combine(_directory, BaselineFileName);

    private string DrsPath => Path.Combine(_directory, DrsFileName);

    private string BootPath => Path.Combine(_directory, BootFileName);

    /// <summary>The saved baseline, or <see langword="null"/>.</summary>
    public GpuBaselineFile? Load() => StateFile.ReadJson<GpuBaselineFile>(BaselinePath, Json, _logger);

    /// <summary>Takes the current settings as the baseline (<paramref name="source"/>: <c>admin</c> or <c>firstStart</c>), replacing any earlier one.</summary>
    public async Task<GpuBaselineFile> CaptureAsync(string source, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Capture(source);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Puts back what differs from the baseline, or takes the current state as the baseline when there is none (a fresh
    /// install still rolls back the first players' changes).
    /// </summary>
    public async Task<GpuRestoreResult> RestoreIfChangedAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            GpuBaselineFile? baseline = Load();
            if (baseline is null)
            {
                _ = Capture("firstStart");
                return new GpuRestoreResult(true, false, []);
            }

            bool drsRestored = RestoreDrs(baseline);
            var restored = new List<string>();
            var current = _display.Read().ToDictionary(s => (s.Key.ToUpperInvariant(), s.Name.ToUpperInvariant()));
            foreach (DisplaySetting setting in baseline.Display)
            {
                if (current.TryGetValue((setting.Key.ToUpperInvariant(), setting.Name.ToUpperInvariant()), out DisplaySetting? now)
                    && now.Kind == setting.Kind && now.Data == setting.Data)
                {
                    continue;
                }

                if (_display.Write(setting))
                {
                    restored.Add($@"{setting.Key}\{setting.Name}");
                }
            }

            if (restored.Count > 0)
            {
                _logger.LogWarning("GPU display settings rolled back to the baseline of {CapturedAt:u}: {Values}", baseline.CapturedAt, string.Join("; ", restored));
            }

            if (!drsRestored && restored.Count == 0)
            {
                _logger.LogInformation("GPU settings match the baseline of {CapturedAt:u} ({Source}); nothing to roll back", baseline.CapturedAt, baseline.Source);
            }

            return new GpuRestoreResult(false, drsRestored, restored);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The rollback at Agent start: once per boot (a restart of the Agent the same day does not roll back a player's
    /// session), never while <paramref name="sessionOpen"/> — it waits for the session to end, looking every
    /// <paramref name="poll"/>. <see langword="null"/> when it did not run (already done this boot).
    /// </summary>
    public async Task<GpuRestoreResult?> RunAtStartAsync(Func<bool> sessionOpen, TimeSpan poll, Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionOpen);
        delay ??= Task.Delay;
        DateTimeOffset bootedAt = _clock.UtcNow - _uptime();
        if (LastBoot() is { } last && (last - bootedAt).Duration() < SameBootTolerance)
        {
            _logger.LogInformation("GPU settings were already checked against the baseline this boot ({Boot:u}); not again after an Agent restart", bootedAt);
            return null;
        }

        bool waited = false;
        while (sessionOpen())
        {
            if (!waited)
            {
                _logger.LogInformation("GPU settings rollback waits for the open session to end");
                waited = true;
            }

            await delay(poll, cancellationToken).ConfigureAwait(false);
        }

        GpuRestoreResult result = await RestoreIfChangedAsync(cancellationToken).ConfigureAwait(false);
        AtomicFile.WriteAllText(BootPath, JsonSerializer.Serialize(new BootMark(bootedAt), Json));
        return result;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    private GpuBaselineFile Capture(string source)
    {
        Directory.CreateDirectory(_directory);
        string? hash = null;
        if (_drs.IsAvailable())
        {
            string temp = AtomicFile.TempPathFor(DrsPath);
            try
            {
                _drs.Export(temp);
                hash = Sha256(temp);
                AtomicFile.Copy(temp, DrsPath);
            }
            finally
            {
                TryDelete(temp);
            }
        }
        else
        {
            _logger.LogInformation("NVIDIA driver API not available: the GPU baseline holds the display scaling values only");
        }

        IReadOnlyList<DisplaySetting> display = _display.Read();
        var baseline = new GpuBaselineFile(FormatVersion, _clock.UtcNow, source, hash, display);
        AtomicFile.WriteAllText(BaselinePath, JsonSerializer.Serialize(baseline, Json));
        _logger.LogWarning(
            "GPU settings saved as this PC's baseline ({Source}): NVIDIA 3D settings {Drs}, {Count} display scaling value(s)",
            source,
            hash is null ? "not available" : $"sha256 {hash[..12]}",
            display.Count);
        return baseline;
    }

    private bool RestoreDrs(GpuBaselineFile baseline)
    {
        if (baseline.DrsSha256 is null || !File.Exists(DrsPath) || !_drs.IsAvailable())
        {
            return false;
        }

        if (!string.Equals(Sha256(DrsPath), baseline.DrsSha256, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("GPU baseline's NVIDIA settings file does not match its hash; not restored (save the baseline again)");
            return false;
        }

        string current = AtomicFile.TempPathFor(Path.Combine(_directory, "drs-current.nvdrs"));
        try
        {
            _drs.Export(current);
            if (string.Equals(Sha256(current), baseline.DrsSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        finally
        {
            TryDelete(current);
        }

        _drs.Import(DrsPath);
        _logger.LogWarning("NVIDIA 3D settings (every program profile) rolled back to the baseline of {CapturedAt:u}", baseline.CapturedAt);
        return true;
    }

    private DateTimeOffset? LastBoot() => StateFile.ReadJson<BootMark>(BootPath, Json, _logger)?.BootedAt;

    private static string Sha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a leftover temp file is harmless
        }
    }

    private sealed record BootMark(DateTimeOffset BootedAt);
}

/// <summary>Runs <see cref="GpuBaselineService.RunAtStartAsync"/> once the Agent started, on a PC with an NVIDIA card.</summary>
public sealed class GpuBaselineStartup : BackgroundService
{
    /// <summary>Delay after the Agent start: the driver and the session settle first.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);

    private readonly GpuBaselineService _baseline;
    private readonly IGpuPanelHost _host;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<GpuBaselineStartup> _logger;

    /// <summary>Creates the startup task.</summary>
    public GpuBaselineStartup(GpuBaselineService baseline, IGpuPanelHost host, IOptionsMonitor<AgentSettings> settings, ILogger<GpuBaselineStartup> logger)
    {
        _baseline = baseline;
        _host = host;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken).ConfigureAwait(false);
            if (!_settings.CurrentValue.Games.GpuPanel.RollbackAtBoot)
            {
                _logger.LogInformation("GPU settings rollback at boot is off (games.gpuPanel.rollbackAtBoot)");
                return;
            }

            if (!GpuPanelService.VendorsOf(await _host.GetGpusAsync(stoppingToken).ConfigureAwait(false)).Contains(GpuPanelKind.Nvidia))
            {
                return;
            }

            _ = await _baseline.RunAtStartAsync(() => _host.SessionOpen, TimeSpan.FromMinutes(1), cancellationToken: stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Agent stopping.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GPU settings could not be checked against the baseline");
        }
    }
}

/// <summary>
/// <see cref="INvidiaDrs"/> through <c>nvapi64.dll</c> (installed with every NVIDIA driver). It exports a single function,
/// <c>nvapi_QueryInterface</c>, which hands out the others by the ids NVIDIA publishes in the NVAPI SDK's
/// <c>nvapi_interface.h</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NvApiDrs : INvidiaDrs
{
    // NVAPI SDK, nvapi_interface.h.
    private const uint IdInitialize = 0x0150E828;
    private const uint IdDrsCreateSession = 0x0694D52E;
    private const uint IdDrsDestroySession = 0xDAD9CFF8;
    private const uint IdDrsLoadSettings = 0x375DBD6B;
    private const uint IdDrsSaveSettings = 0xFCBC7E14;
    private const uint IdDrsLoadSettingsFromFile = 0xD3EDE889;
    private const uint IdDrsSaveSettingsToFile = 0x2BE25DF8;

    /// <summary><c>NVAPI_UNICODE_STRING_MAX</c>: an <c>NvAPI_UnicodeString</c> is a buffer of this many UTF-16 units.</summary>
    private const int UnicodeStringMax = 2048;

    private readonly object _gate = new();
    private nint _query;
    private bool? _available;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NoArgs();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateSession(out nint session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SessionCall(nint session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SessionFile(nint session, nint fileName);

    /// <inheritdoc />
    public bool IsAvailable()
    {
        lock (_gate)
        {
            if (_available is { } known)
            {
                return known;
            }

            _available = false;
            if (!NativeLibrary.TryLoad("nvapi64.dll", out nint library) || !NativeLibrary.TryGetExport(library, "nvapi_QueryInterface", out nint query))
            {
                return false;
            }

            _query = query;
            int status = Function<NoArgs>(IdInitialize)();
            _available = status == 0;
            return _available.Value;
        }
    }

    /// <inheritdoc />
    public void Export(string path) => WithSession(session =>
    {
        Check(Function<SessionCall>(IdDrsLoadSettings)(session), "NvAPI_DRS_LoadSettings");
        WithUnicode(path, name => Check(Function<SessionFile>(IdDrsSaveSettingsToFile)(session, name), "NvAPI_DRS_SaveSettingsToFile"));
    });

    /// <inheritdoc />
    public void Import(string path) => WithSession(session =>
    {
        WithUnicode(path, name => Check(Function<SessionFile>(IdDrsLoadSettingsFromFile)(session, name), "NvAPI_DRS_LoadSettingsFromFile"));
        Check(Function<SessionCall>(IdDrsSaveSettings)(session), "NvAPI_DRS_SaveSettings");
    });

    private void WithSession(Action<nint> action)
    {
        if (!IsAvailable())
        {
            throw new GpuSettingsException("nvapi64.dll is not available");
        }

        lock (_gate)
        {
            Check(Function<CreateSession>(IdDrsCreateSession)(out nint session), "NvAPI_DRS_CreateSession");
            try
            {
                action(session);
            }
            finally
            {
                _ = Function<SessionCall>(IdDrsDestroySession)(session);
            }
        }
    }

    private static void WithUnicode(string path, Action<nint> action)
    {
        if (path.Length >= UnicodeStringMax)
        {
            throw new GpuSettingsException($"path too long for NvAPI: {path}");
        }

        nint buffer = Marshal.AllocHGlobal(UnicodeStringMax * sizeof(char));
        try
        {
            var chars = new char[UnicodeStringMax];
            path.CopyTo(0, chars, 0, path.Length);
            Marshal.Copy(chars, 0, buffer, UnicodeStringMax);
            action(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private T Function<T>(uint id)
        where T : Delegate
    {
        nint pointer = Marshal.GetDelegateForFunctionPointer<QueryInterface>(_query)(id);
        return pointer == 0
            ? throw new GpuSettingsException($"NvAPI function 0x{id:X8} not found in this driver")
            : Marshal.GetDelegateForFunctionPointer<T>(pointer);
    }

    private static void Check(int status, string call)
    {
        if (status != 0)
        {
            throw new GpuSettingsException($"{call} failed: NvAPI status {status}");
        }
    }
}

/// <summary>
/// <see cref="IDisplayScalingRegistry"/>: Windows' own per-display scaling (<c>Scaling</c> of every display path under
/// <c>HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration</c>, the database <c>SetDisplayConfig</c>
/// keeps — stretched, centred, aspect ratio, what the NVIDIA panel's «Во весь экран» sets) and the NVIDIA driver's own
/// per-monitor values whose name says scaling (under <c>Services\nvlddmkm\State\DisplayDatabase</c>, where its
/// «scaling on the GPU» and «override the games' scaling mode» live). Values written back at boot take effect when
/// Windows next sets the display mode — the sign-in that follows.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDisplayScalingRegistry : IDisplayScalingRegistry
{
    /// <summary>Windows' display configuration database.</summary>
    public const string ConfigurationKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration";

    /// <summary>The NVIDIA driver's per-monitor database.</summary>
    public const string NvidiaDisplayKey = @"SYSTEM\CurrentControlSet\Services\nvlddmkm\State\DisplayDatabase";

    private const int MaxDepth = 4;
    private readonly ILogger<WindowsDisplayScalingRegistry> _logger;

    /// <summary>Creates the registry layer.</summary>
    public WindowsDisplayScalingRegistry(ILogger<WindowsDisplayScalingRegistry> logger) => _logger = logger;

    /// <summary>Whether a value named <paramref name="name"/> under <paramref name="root"/> belongs to the baseline.</summary>
    public static bool IsScalingValue(string root, string name) =>
        root == ConfigurationKey
            ? string.Equals(name, "Scaling", StringComparison.OrdinalIgnoreCase)
            : name.Contains("Scaling", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public IReadOnlyList<DisplaySetting> Read()
    {
        var result = new List<DisplaySetting>();
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (string root in new[] { ConfigurationKey, NvidiaDisplayKey })
        {
            try
            {
                using RegistryKey? key = hklm.OpenSubKey(root);
                if (key is not null)
                {
                    Walk(key, root, root, 0, result);
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                _logger.LogDebug(ex, "Display settings under {Root} not readable", root);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public bool Write(DisplaySetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        if (!Enum.TryParse(setting.Kind, out RegistryValueKind kind) || kind is not (RegistryValueKind.DWord or RegistryValueKind.Binary or RegistryValueKind.QWord))
        {
            return false;
        }

        try
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? key = hklm.OpenSubKey(setting.Key, writable: true);
            if (key is null)
            {
                return false;
            }

            byte[] data = Convert.FromBase64String(setting.Data);
            object value = kind switch
            {
                RegistryValueKind.DWord => BitConverter.ToInt32(data),
                RegistryValueKind.QWord => BitConverter.ToInt64(data),
                _ => data,
            };
            key.SetValue(setting.Name, value, kind);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or FormatException or ArgumentException)
        {
            _logger.LogWarning(ex, @"Display setting {Key}\{Name} could not be written back", setting.Key, setting.Name);
            return false;
        }
    }

    private static void Walk(RegistryKey key, string root, string path, int depth, List<DisplaySetting> result)
    {
        foreach (string name in key.GetValueNames())
        {
            if (!IsScalingValue(root, name))
            {
                continue;
            }

            RegistryValueKind kind = key.GetValueKind(name);
            byte[]? data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
            {
                int i when kind == RegistryValueKind.DWord => BitConverter.GetBytes(i),
                long l when kind == RegistryValueKind.QWord => BitConverter.GetBytes(l),
                byte[] b => b,
                _ => null,
            };
            if (data is not null)
            {
                result.Add(new DisplaySetting(path, name, kind.ToString(), Convert.ToBase64String(data)));
            }
        }

        if (depth >= MaxDepth)
        {
            return;
        }

        foreach (string sub in key.GetSubKeyNames())
        {
            using RegistryKey? child = key.OpenSubKey(sub);
            if (child is not null)
            {
                Walk(child, root, path + "\\" + sub, depth + 1, result);
            }
        }
    }
}
