using ClubShell.Agent.Policy;
using ClubShell.Core.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-127: players may change NVIDIA's settings; the club's come back after a reboot. The administrator saves the baseline,
/// a PC without one takes its first state as it, and the first Agent start after every boot — never during a session —
/// puts back what differs (the driver's 3D settings database, the display scaling values).
/// </summary>
public sealed class GpuBaselineTests : IDisposable
{
    private const string Path1 = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration\SET1\00\00";
    private const string Path2 = @"SYSTEM\CurrentControlSet\Services\nvlddmkm\State\DisplayDatabase\GBT2500";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "clubshell-gpu-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDrs _drs = new();
    private readonly FakeDisplay _display = new();
    private readonly Time _time = new(new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
    private TimeSpan _uptime = TimeSpan.FromMinutes(1);

    public GpuBaselineTests()
    {
        _display.Values[(Path1, "Scaling")] = Dword(4);
        _display.Values[(Path2, "ScalingConfig")] = "AQID";
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private GpuBaselineService Service() => new(_drs, _display, _dir, new SystemClock(_time), NullLogger<GpuBaselineService>.Instance, () => _uptime);

    private static string Dword(int value) => Convert.ToBase64String(BitConverter.GetBytes(value));

    [Fact]
    public async Task The_administrator_saves_the_baseline()
    {
        using var service = Service();
        var saved = await service.CaptureAsync("admin", CancellationToken.None);

        saved.Source.Should().Be("admin");
        saved.DrsSha256.Should().NotBeNullOrEmpty();
        saved.Display.Should().HaveCount(2);
        File.Exists(Path.Combine(_dir, GpuBaselineService.DrsFileName)).Should().BeTrue();
        service.Load().Should().BeEquivalentTo(saved);
        Directory.EnumerateFiles(_dir, "*.tmp*").Should().BeEmpty("the files are written through temporaries");
    }

    [Fact]
    public async Task Without_a_baseline_the_first_state_becomes_it()
    {
        using var service = Service();
        var result = await service.RestoreIfChangedAsync(CancellationToken.None);

        result.Captured.Should().BeTrue();
        service.Load()!.Source.Should().Be("firstStart");
        _drs.Imports.Should().Be(0);
    }

    [Fact]
    public async Task What_a_player_changed_is_put_back_and_nothing_else()
    {
        using var service = Service();
        await service.CaptureAsync("admin", CancellationToken.None);

        // The player turned «Override the scaling mode» off and changed a 3D setting.
        _drs.Database = "player's settings";
        _display.Values[(Path1, "Scaling")] = Dword(2);
        var result = await service.RestoreIfChangedAsync(CancellationToken.None);

        result.DrsRestored.Should().BeTrue();
        _drs.Database.Should().Be("club settings");
        result.DisplayRestored.Should().Equal($@"{Path1}\Scaling");
        _display.Values[(Path1, "Scaling")].Should().Be(Dword(4));
        _display.Writes.Should().Be(1);

        // Equal now: nothing is written again (a diskless PC whose C: came back from the image).
        var again = await service.RestoreIfChangedAsync(CancellationToken.None);
        again.Should().Match<GpuRestoreResult>(r => !r.Captured && !r.DrsRestored && r.DisplayRestored.Count == 0);
        _drs.Imports.Should().Be(1);
        _display.Writes.Should().Be(1);
    }

    [Fact]
    public async Task A_monitor_that_is_gone_is_skipped()
    {
        using var service = Service();
        await service.CaptureAsync("admin", CancellationToken.None);
        _display.Values.Remove((Path2, "ScalingConfig"));
        _display.MissingKeys.Add(Path2);

        (await service.RestoreIfChangedAsync(CancellationToken.None)).DisplayRestored.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_the_driver_api_the_display_values_still_roll_back()
    {
        _drs.Available = false;
        using var service = Service();
        var saved = await service.CaptureAsync("admin", CancellationToken.None);
        saved.DrsSha256.Should().BeNull();

        _display.Values[(Path2, "ScalingConfig")] = "BAUG";
        var result = await service.RestoreIfChangedAsync(CancellationToken.None);
        result.DrsRestored.Should().BeFalse();
        result.DisplayRestored.Should().ContainSingle();
    }

    [Fact]
    public async Task Once_per_boot_and_never_during_a_session()
    {
        using var service = Service();
        await service.CaptureAsync("admin", CancellationToken.None);
        _drs.Database = "player's settings";

        // A session is open at the first start after the boot (the PC came back mid-session): it waits for the end.
        int looks = 0;
        bool open = true;
        var result = await service.RunAtStartAsync(
            () => open,
            TimeSpan.FromMinutes(1),
            (_, _) =>
            {
                looks++;
                _drs.Database.Should().Be("player's settings", "nothing is touched while the session is open");
                open = looks < 3;
                return Task.CompletedTask;
            });
        looks.Should().Be(3);
        result!.DrsRestored.Should().BeTrue();

        // The Agent restarts an hour later (an update): same boot, the player's new change stays.
        _drs.Database = "player's settings";
        _time.Advance(TimeSpan.FromHours(1));
        _uptime += TimeSpan.FromHours(1);
        (await service.RunAtStartAsync(() => false, TimeSpan.FromMinutes(1))).Should().BeNull();
        _drs.Database.Should().Be("player's settings");

        // After a reboot it is rolled back.
        _time.Advance(TimeSpan.FromMinutes(5));
        _uptime = TimeSpan.FromMinutes(1);
        (await service.RunAtStartAsync(() => false, TimeSpan.FromMinutes(1)))!.DrsRestored.Should().BeTrue();
        _drs.Database.Should().Be("club settings");
    }

    [Theory]
    [InlineData(WindowsDisplayScalingRegistry.ConfigurationKey, "Scaling", true)]
    [InlineData(WindowsDisplayScalingRegistry.ConfigurationKey, "PrimSurfSize.cx", false)]
    [InlineData(WindowsDisplayScalingRegistry.NvidiaDisplayKey, "ScalingConfig", true)]
    [InlineData(WindowsDisplayScalingRegistry.NvidiaDisplayKey, "EDID", false)]
    public void Only_scaling_values_are_kept(string root, string name, bool kept) =>
        WindowsDisplayScalingRegistry.IsScalingValue(root, name).Should().Be(kept);

    private sealed class FakeDrs : INvidiaDrs
    {
        public bool Available { get; set; } = true;

        public string Database { get; set; } = "club settings";

        public int Imports { get; private set; }

        public bool IsAvailable() => Available;

        public void Export(string path) => File.WriteAllText(path, Database);

        public void Import(string path)
        {
            Database = File.ReadAllText(path);
            Imports++;
        }
    }

    private sealed class FakeDisplay : IDisplayScalingRegistry
    {
        public Dictionary<(string Key, string Name), string> Values { get; } = [];

        public HashSet<string> MissingKeys { get; } = [];

        public int Writes { get; private set; }

        public IReadOnlyList<DisplaySetting> Read() => Values.Select(v => new DisplaySetting(v.Key.Key, v.Key.Name, v.Key.Name == "Scaling" ? "DWord" : "Binary", v.Value)).ToList();

        public bool Write(DisplaySetting setting)
        {
            if (MissingKeys.Contains(setting.Key))
            {
                return false;
            }

            Values[(setting.Key, setting.Name)] = setting.Data;
            Writes++;
            return true;
        }
    }

    private sealed class Time(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
