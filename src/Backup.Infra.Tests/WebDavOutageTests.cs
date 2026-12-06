using System.Diagnostics;
using Backup.Core;
using Backup.Infra.Process;
using Backup.Infra.Rclone;
using Backup.Infra.Restic;
using Xunit;

namespace Backup.Infra.Tests;

/// <summary>What happens when the network to a WebDAV server is lost in the middle of a backup.</summary>
public sealed class WebDavOutageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("webdav-outage").FullName;
    private readonly WebDavServer _server;
    private readonly WebDavRemotes _remotes = new(new ProcessRunner());
    private readonly ResticClient _restic;
    private readonly StorageDevice _device;
    private readonly string _source;

    public WebDavOutageTests()
    {
        string served = Directory.CreateDirectory(Path.Combine(_root, "served")).FullName;
        _server = new WebDavServer(served, "bob", "pw");
        _device = new StorageDevice("nas", "NAS", StorageDeviceKind.WebDav, Url: _server.Url, Username: "bob", Password: "pw").Validated();
        _remotes.Register(_device);
        _restic = new ResticClient(new ProcessRunner(), new ResticOptions(RcloneConfigFile: Path.Combine(_root, "none.conf"), MaxRetryReports: 3), _remotes);

        // Random data, so that restic cannot make it smaller and the upload takes a while.
        _source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        byte[] data = new byte[2 * 1024 * 1024];
        for (int i = 0; i < 40; i++)
        {
            new Random(i).NextBytes(data);
            File.WriteAllBytes(Path.Combine(_source, $"f{i}.bin"), data);
        }
    }

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, true);
    }

    private ResticRepository Repository => new($"rclone:{_device.RcloneRemote}:/repo", "repo-pw");

    [Fact]
    public async Task A_backup_cut_off_by_a_lost_server_ends_with_an_error_and_the_next_backup_goes_through()
    {
        await _restic.InitAsync(Repository, TestContext.Current.CancellationToken);
        Stopwatch clock = Stopwatch.StartNew();

        // The server goes away as soon as the first data has been uploaded.
        string data = Path.Combine(_server.Root, "repo", "data");
        Task cut = Task.Run(async () =>
        {
            while (!Directory.Exists(data) || Directory.GetFiles(data, "*", SearchOption.AllDirectories).Length == 0)
            {
                await Task.Delay(20);
            }

            _server.Stop();
        }, TestContext.Current.CancellationToken);

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        Exception? failure = await Record.ExceptionAsync(() => _restic.BackupAsync(Repository, _source, null, limit.Token));
        await cut;
        TimeSpan took = clock.Elapsed;

        Assert.NotNull(failure);
        Assert.False(limit.IsCancellationRequested, $"The backup hung for {took} after the server was lost.");
        Assert.Equal("connection_lost", Assert.IsType<ExternalToolException>(failure).Code);

        // The server is back: the same repository must work again, whatever was left half-way.
        _server.Start();
        await _restic.UnlockAsync(Repository, TestContext.Current.CancellationToken);
        ResticBackupSummary summary = await _restic.BackupAsync(Repository, _source, null, TestContext.Current.CancellationToken);
        Assert.False(summary.Incomplete);
        Assert.True((await _restic.CheckAsync(Repository, ResticCheckMode.Full, 10, null, TestContext.Current.CancellationToken)).Ok);
    }
}
