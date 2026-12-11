using Backup.Core;
using Backup.Infra.Process;
using Backup.Infra.Rclone;
using Backup.Infra.Restic;
using Backup.Infra.Storage;
using Xunit;

namespace Backup.Infra.Tests;

public sealed class WebDavRemoteTests : IDisposable
{
    // Spaces, quotes and a dollar sign: a password must get through unchanged.
    private const string Password = "pa ss'\"$word&1";

    private readonly string _root = Directory.CreateTempSubdirectory("webdav-test").FullName;
    private readonly WebDavServer _server;
    private readonly WebDavRemotes _remotes = new(new ProcessRunner());
    private readonly StorageDevice _device;
    private readonly RcloneClient _rclone;
    private readonly ResticClient _restic;

    public WebDavRemoteTests()
    {
        string served = Directory.CreateDirectory(Path.Combine(_root, "served")).FullName;
        Directory.CreateDirectory(Path.Combine(served, "photos"));
        Directory.CreateDirectory(Path.Combine(served, "music"));
        File.WriteAllText(Path.Combine(served, "readme.txt"), "x");
        _server = new WebDavServer(served, "bob", Password);
        _device = new StorageDevice("nas", "NAS", StorageDeviceKind.WebDav, Url: _server.Url, Username: "bob", Password: Password).Validated();
        // No rclone config file exists: the remote is defined by the environment alone.
        string config = Path.Combine(_root, "none.conf");
        _rclone = new RcloneClient(new ProcessRunner(), new RcloneOptions(ConfigFile: config), _remotes);
        _restic = new ResticClient(new ProcessRunner(), new ResticOptions(RcloneConfigFile: config), _remotes);
        new DeviceResolver(new NoDisks(), _remotes).Resolve(new StorageObject("o1", "nas", "/", true, "pw"), _device, forWrite: true);
    }

    private sealed class NoDisks : Backup.Infra.Disks.IDiskProbe
    {
        public Backup.Infra.Disks.DiskStatus Check(string uuid) => throw new InvalidOperationException();
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, true);
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Remote => _device.RcloneRemote!;

    [Fact]
    public async Task The_server_is_a_remote_that_is_ready_without_any_rclone_config()
    {
        Assert.Contains(Remote, await _rclone.ListRemotesAsync(Ct));
        Assert.Equal(RemoteState.Ready, (await _rclone.CheckRemoteAsync(Remote, Ct)).State);
    }

    [Fact]
    public async Task Directories_of_the_server_are_listed_and_files_are_not()
    {
        IReadOnlyList<RcloneEntry> entries = await _rclone.ListDirectoriesAsync(Remote, "/", Ct);
        Assert.Equal(["music", "photos"], entries.Select(e => e.Name));
    }

    [Fact]
    public async Task A_wrong_password_makes_the_remote_unreachable_and_is_not_shown()
    {
        WebDavRemotes wrong = new(new ProcessRunner());
        wrong.Register(_device with { Password = "not-the-password" });
        RcloneClient client = new(new ProcessRunner(), new RcloneOptions(ConfigFile: Path.Combine(_root, "none.conf")), wrong);

        RemoteStatus status = await client.CheckRemoteAsync(Remote, Ct);

        Assert.Equal(RemoteState.Unreachable, status.State);
        Assert.False(string.IsNullOrWhiteSpace(status.Message));
        Assert.DoesNotContain("not-the-password", status.Message);
    }

    [Fact]
    public async Task A_repository_on_the_server_works_end_to_end_and_its_files_are_on_the_server()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "over webdav");
        ResticRepository repository = new($"rclone:{Remote}:/repo", "repo-pw");

        Assert.False(await _restic.ExistsAsync(repository, Ct));
        await _restic.InitAsync(repository, Ct);
        ResticBackupSummary summary = await _restic.BackupAsync(repository, source, null, Ct);
        Assert.True((await _restic.CheckAsync(repository, ResticCheckMode.Full, 10, null, Ct)).Ok);

        string target = Path.Combine(_root, "restored");
        await _restic.RestoreAsync(repository, summary.SnapshotId, target, null, null, Ct);
        Assert.Equal("over webdav", File.ReadAllText(Path.Combine(target, source.TrimStart('/'), "a.txt")));
        Assert.True(Directory.Exists(Path.Combine(_server.Root, "repo", "data")));
    }

    [Fact]
    public async Task A_wrong_password_for_the_server_makes_restic_fail_without_showing_it()
    {
        WebDavRemotes wrong = new(new ProcessRunner());
        wrong.Register(_device with { Password = "not-the-password" });
        ResticClient client = new(new ProcessRunner(), new ResticOptions(RcloneConfigFile: Path.Combine(_root, "none.conf")), wrong);

        ExternalToolException error = await Assert.ThrowsAsync<ExternalToolException>(
            () => client.InitAsync(new ResticRepository($"rclone:{Remote}:/repo", "repo-pw"), Ct));

        Assert.DoesNotContain("not-the-password", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_server.Root, "repo")));
    }

    [Fact]
    public async Task A_sync_to_the_server_copies_the_files()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;
        File.WriteAllText(Path.Combine(source, "n.txt"), "note");

        RcloneSyncPlan plan = await _rclone.PlanSyncAsync(source, $"{Remote}:/backup", Ct);
        Assert.Equal(1, plan.CopyCount);
        await _rclone.SyncAsync(source, $"{Remote}:/backup", 0, null, Ct);

        Assert.Equal("note", File.ReadAllText(Path.Combine(_server.Root, "backup", "n.txt")));
    }

    [Fact]
    public async Task DirectoryExistsAsync_is_true_for_a_present_directory_and_false_after_it_is_deleted()
    {
        string target = Path.Combine(_server.Root, "repo");
        Directory.CreateDirectory(target);

        Assert.True(await _rclone.DirectoryExistsAsync($"{Remote}:/repo", Ct));

        Directory.Delete(target, true);

        Assert.False(await _rclone.DirectoryExistsAsync($"{Remote}:/repo", Ct));
    }

    [Fact]
    public void The_resolver_makes_the_server_a_remote_location_and_defines_it()
    {
        WebDavRemotes remotes = new(new ProcessRunner());
        ResolvedLocation location = new DeviceResolver(new NoDisks(), remotes)
            .Resolve(new StorageObject("o2", "nas", "/backup/", true, "pw"), _device, forWrite: true);

        Assert.Null(location.FileSystemPath);
        Assert.Equal(Remote, location.RcloneRemote);
        Assert.Equal($"rclone:{Remote}:/backup/", location.ResticLocation);
        Assert.Contains(Password, remotes.Secrets);
    }
}
