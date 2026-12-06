using System.Collections.Concurrent;
using Backup.Core;
using Backup.Infra.Process;

namespace Backup.Infra.Rclone;

/// <summary>
/// The WebDAV servers that are known to the program, as rclone remotes. They are not written into the rclone
/// config file: each rclone and restic process gets them through environment variables (RCLONE_CONFIG_NAME_TYPE
/// and so on), so the password lives only in the state of the program and in the environment of the child.
/// </summary>
public sealed class WebDavRemotes(IProcessRunner runner, string rcloneExecutable = "rclone")
{
    private sealed record Entry(string Url, string Username, string Password)
    {
        public string? Obscured { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    /// <summary>Makes the remote of a WebDAV device known, or changes it if the device was changed.</summary>
    public void Register(StorageDevice device)
    {
        if (device.Kind != StorageDeviceKind.WebDav)
        {
            return;
        }

        Entry entry = new(device.Url!, device.Username!, device.Password!);
        _entries.AddOrUpdate(device.RcloneRemote!, entry, (_, old) =>
            old.Url == entry.Url && old.Username == entry.Username && old.Password == entry.Password ? old : entry);
    }

    /// <summary>The passwords, to be removed from what is logged or shown.</summary>
    public IReadOnlyList<string> Secrets => [.. _entries.Values.SelectMany(e => new[] { e.Password, e.Obscured }).OfType<string>()];

    /// <summary>The variables that define every known remote.</summary>
    public async Task<IReadOnlyDictionary<string, string?>> EnvironmentAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, string?> environment = [];
        foreach ((string remote, Entry entry) in _entries.ToArray())
        {
            // rclone takes a password that is hidden with its own fixed key, not the plain one.
            entry.Obscured ??= await ObscureAsync(entry.Password, cancellationToken);
            string prefix = "RCLONE_CONFIG_" + remote.ToUpperInvariant().Replace('-', '_').Replace('.', '_') + "_";
            environment[prefix + "TYPE"] = "webdav";
            environment[prefix + "URL"] = entry.Url;
            environment[prefix + "VENDOR"] = "other";
            environment[prefix + "USER"] = entry.Username;
            environment[prefix + "PASS"] = entry.Obscured;
        }

        if (environment.Count > 0)
        {
            // A lost network must show as a failed request within seconds, not after rclone's defaults (a minute to connect,
            // five minutes without data, ten retries), or restic cannot tell that it has to give up. The timeout counts
            // the time without any data moving, so a slow upload is not cut.
            environment["RCLONE_CONTIMEOUT"] = "15s";
            environment["RCLONE_TIMEOUT"] = "30s";
            environment["RCLONE_LOW_LEVEL_RETRIES"] = "2";
            environment["RCLONE_RETRIES"] = "2";
        }

        return environment;
    }

    private async Task<string> ObscureAsync(string password, CancellationToken cancellationToken)
    {
        // The password goes in on the standard input, never in the arguments.
        ProcessResult result = await runner.RunAsync(
            new ProcessSpec(rcloneExecutable, ["obscure", "-"], StandardInput: password), null, null, cancellationToken);
        string obscured = result.StandardOutput.Trim();
        if (!result.Succeeded || obscured.Length == 0)
        {
            throw new ExternalToolException("rclone_failed", "rclone could not prepare the password of a WebDAV server.", result.ExitCode);
        }

        return obscured;
    }
}
