using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Users;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClubShell.Agent.Tests;

/// <summary>A pooled account's launcher files: touched only with the kiosk user's rights, and put back afterwards.</summary>
public sealed class ProfileFilesTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly GuardedAccess _access = new();
    private readonly ProfileFiles _files;

    public ProfileFilesTests() => _files = new ProfileFiles(new Profile(_dir.Root), _access, NullLogger.Instance);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_patched_file_comes_back_and_a_new_one_goes()
    {
        string old = _dir.File("Local/launcher/old.ini", "before");
        string added = _files.Local("launcher", "new.ini");
        var backups = new FileBackups(_files);

        await _files.WriteTextAsync(old, "patched", backups, CancellationToken.None);
        await _files.WriteTextAsync(old, "patched again", backups, CancellationToken.None);
        await _files.WriteTextAsync(added, "secret", backups, CancellationToken.None);
        File.ReadAllText(old).Should().Be("patched again");
        await backups.RestoreAsync(CancellationToken.None);

        File.ReadAllText(old).Should().Be("before");
        File.Exists(added).Should().BeFalse();
    }

    [Fact]
    public async Task One_file_that_cannot_be_put_back_does_not_keep_the_others()
    {
        string blocked = _files.Local("a.ini");
        string added = _files.Local("b.ini");
        var backups = new FileBackups(_files);
        await _files.WriteTextAsync(blocked, "secret", backups, CancellationToken.None);
        await _files.WriteTextAsync(added, "secret", backups, CancellationToken.None);

        _access.RefuseNext = true;
        await FluentActions.Awaiting(() => backups.RestoreAsync(CancellationToken.None)).Should().ThrowAsync<IOException>();

        File.Exists(blocked).Should().BeTrue();
        File.Exists(added).Should().BeFalse();
    }

    [Fact]
    public async Task Without_the_kiosk_users_rights_nothing_is_read_or_written()
    {
        string old = _dir.File("Local/old.ini", "before");
        _access.Refuse = true;
        var backups = new FileBackups(_files);

        await FluentActions.Awaiting(() => _files.ReadTextAsync(old, CancellationToken.None)).Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Awaiting(() => _files.WriteTextAsync(old, "patched", backups, CancellationToken.None)).Should().ThrowAsync<UnauthorizedAccessException>();

        File.ReadAllText(old).Should().Be("before");
        backups.ToResult(null).RestoreAction.Should().BeNull("nothing was changed");
    }

    [Fact]
    public async Task Lines_and_missing_files_read_as_expected()
    {
        string file = _dir.File("Local/x.yml", "user:\r\n  login: a\r\n");

        (await _files.ReadLinesAsync(file, CancellationToken.None)).Should().Equal("user:", "  login: a");
        (await _files.ReadLinesAsync(_files.Local("no", "file"), CancellationToken.None)).Should().BeNull();
    }

    private sealed class GuardedAccess : IKioskFileAccess
    {
        public bool Refuse { get; set; }

        public bool RefuseNext { get; set; }

        public T Run<T>(Func<T> action)
        {
            bool refuse = Refuse || RefuseNext;
            RefuseNext = false;
            return refuse ? throw new UnauthorizedAccessException("refused") : action();
        }
    }

    private sealed class Profile(string root) : IKioskProfilePaths
    {
        public string LocalAppData { get; } = Path.Combine(root, "Local");

        public string RoamingAppData { get; } = Path.Combine(root, "Roaming");

        public string UserProfile { get; } = root;
    }
}
