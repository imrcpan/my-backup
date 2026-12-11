using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Backup.Infra.Logging;
using Backup.Infra.Process;

namespace Backup.Infra.Rclone;

/// <param name="ConfigFile">Passed as --config; the default config of rclone if null.</param>
public sealed record RcloneOptions(string ExecutablePath = "rclone", string? ConfigFile = null);

public enum RemoteState
{
    /// <summary>rclone has no remote of this name.</summary>
    NotConfigured,

    /// <summary>The remote is configured but rclone could not reach it.</summary>
    Unreachable,

    Ready,
}

public sealed record RemoteStatus(RemoteState State, string? Message = null);

public sealed record RcloneEntry(string Name, bool IsDir);

internal sealed record RcloneJsonEntry(string Name, bool IsDir);

/// <param name="Action">"copy" or "delete".</param>
public sealed record RcloneSyncItem(string Action, string Path, long Size);

/// <summary>What a sync would do to the target. Nothing is changed by making this.</summary>
/// <param name="Items">The first <see cref="RcloneClient.MaxPlanItems"/> of <paramref name="AllItems"/>: the deletions come first, as they matter most.</param>
/// <param name="AllItems">Every deletion and then every copy, each group by path; cut at <see cref="RcloneClient.MaxDiffItems"/>.</param>
public sealed record RcloneSyncPlan(
    long CopyCount,
    long DeleteCount,
    long BytesToCopy,
    IReadOnlyList<RcloneSyncItem> Items,
    bool ItemsTruncated,
    long BytesToDelete,
    IReadOnlyList<RcloneSyncItem> AllItems,
    bool AllItemsTruncated);

public sealed record RcloneSyncProgress(long Bytes, long TotalBytes, long Transfers, long TotalTransfers);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RcloneJsonEntry[]))]
internal sealed partial class RcloneJson : JsonSerializerContext;

public interface IRcloneClient
{
    Task<IReadOnlyList<string>> ListRemotesAsync(CancellationToken cancellationToken = default);

    Task<RemoteStatus> CheckRemoteAsync(string remote, CancellationToken cancellationToken = default);

    /// <summary>Lists the directories directly below a path of a remote.</summary>
    Task<IReadOnlyList<RcloneEntry>> ListDirectoriesAsync(string remote, string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a Google Drive remote. rclone opens a browser for the user to sign in
    /// and waits, so this ends when the user finishes or when it is cancelled.
    /// </summary>
    Task CreateGoogleDriveRemoteAsync(string remote, Action<string>? onLine = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether a directory exists. <paramref name="spec"/> is a local path or "remote:/path".
    /// Returns false when the path is not found; throws when the check itself failed (the server is unreachable, the
    /// remote is not configured, …).
    /// </summary>
    Task<bool> DirectoryExistsAsync(string spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds what making <paramref name="target"/> look like <paramref name="source"/> would copy and delete.
    /// Both are a directory or "remote:/path".
    /// </summary>
    Task<RcloneSyncPlan> PlanSyncAsync(string source, string target, CancellationToken cancellationToken = default, Action<RcloneSyncItem>? onItem = null);

    /// <summary>
    /// Makes the target look like the source. It stops before it deletes more than
    /// <paramref name="maxDeletes"/> files, which is what the user was shown and confirmed.
    /// Pass -1 for no limit (used by direct sync, which skips planning).
    /// </summary>
    Task SyncAsync(string source, string target, long maxDeletes, Action<RcloneSyncProgress>? onProgress = null, CancellationToken cancellationToken = default);
}

public sealed partial class RcloneClient(IProcessRunner runner, RcloneOptions? options = null, WebDavRemotes? webDav = null) : IRcloneClient
{
    private readonly RcloneOptions _options = options ?? new RcloneOptions();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex RemoteNamePattern();

    public async Task<IReadOnlyList<string>> ListRemotesAsync(CancellationToken cancellationToken = default)
    {
        ProcessResult result = await RunAsync(["listremotes"], null, cancellationToken);
        Ensure(result);
        return [.. result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(r => r.TrimEnd(':'))];
    }

    public async Task<RemoteStatus> CheckRemoteAsync(string remote, CancellationToken cancellationToken = default)
    {
        ValidateRemote(remote);
        if (!(await ListRemotesAsync(cancellationToken)).Contains(remote))
        {
            return new RemoteStatus(RemoteState.NotConfigured);
        }

        ProcessResult result = await RunAsync(["lsjson", "--dirs-only", "--max-depth", "1", "--contimeout", "15s", "--timeout", "30s", "--retries", "1", "--low-level-retries", "1", remote + ":"], null, cancellationToken);
        return result.Succeeded
            ? new RemoteStatus(RemoteState.Ready)
            : new RemoteStatus(RemoteState.Unreachable, Clean(result.StandardError));
    }

    public async Task<IReadOnlyList<RcloneEntry>> ListDirectoriesAsync(string remote, string path, CancellationToken cancellationToken = default)
    {
        ValidateRemote(remote);
        string normalized = Backup.Core.StoragePath.Normalize(path);
        ProcessResult result = await RunAsync(["lsjson", "--dirs-only", "--max-depth", "1", "--contimeout", "15s", "--timeout", "30s", "--retries", "1", "--low-level-retries", "1", remote + ":" + normalized], null, cancellationToken);
        Ensure(result);
        RcloneJsonEntry[] entries = JsonSerializer.Deserialize(result.StandardOutput, RcloneJson.Default.RcloneJsonEntryArray) ?? [];
        return [.. entries.Select(e => new RcloneEntry(e.Name, e.IsDir)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public async Task CreateGoogleDriveRemoteAsync(string remote, Action<string>? onLine = null, CancellationToken cancellationToken = default)
    {
        ValidateRemote(remote);
        SecretRedactor redactor = new(webDav?.Secrets ?? []);
        ProcessResult result = await RunAsync(["config", "create", remote, "drive", "scope=drive"], line => onLine?.Invoke(redactor.Redact(line)), cancellationToken);
        Ensure(result);
    }

    public const int MaxPlanItems = 500;

    /// <summary>How many entries of a plan are kept whole, for the complete diff that the user can download.</summary>
    public const int MaxDiffItems = 1_000_000;

    public async Task<RcloneSyncPlan> PlanSyncAsync(string source, string target, CancellationToken cancellationToken = default, Action<RcloneSyncItem>? onItem = null)
    {
        ValidateLocation(source);
        ValidateLocation(target);
        List<RcloneSyncItem> copyItems = [], deleteItems = [];
        long copies = 0, deletes = 0, bytes = 0, deletedBytes = 0;
        ProcessResult result = await RunAsync(
            ["sync", "--dry-run", "--use-json-log", "-v", "--stats", "0", "--", source, target],
            null,
            cancellationToken,
            line =>
            {
                if (ParseSkipped(line) is not (string action, string path, long size) || action is not ("copy" or "delete"))
                {
                    return;
                }

                onItem?.Invoke(new RcloneSyncItem(action, path, size));
                if (action == "copy")
                {
                    copies++;
                    bytes += size;
                    if (copyItems.Count < MaxDiffItems)
                    {
                        copyItems.Add(new RcloneSyncItem(action, path, size));
                    }
                }
                else
                {
                    deletes++;
                    deletedBytes += size;
                    if (deleteItems.Count < MaxDiffItems)
                    {
                        deleteItems.Add(new RcloneSyncItem(action, path, size));
                    }
                }
            });
        Ensure(result);

        // What is deleted is shown first, and in a fixed order, whatever the order in which rclone found it.
        deleteItems.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        copyItems.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        List<RcloneSyncItem> all = [.. deleteItems.Concat(copyItems).Take(MaxDiffItems)];
        List<RcloneSyncItem> first = [.. all.Take(MaxPlanItems)];
        return new RcloneSyncPlan(copies, deletes, bytes, first, copies + deletes > first.Count, deletedBytes, all, copies + deletes > all.Count);
    }

    public async Task SyncAsync(string source, string target, long maxDeletes, Action<RcloneSyncProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ValidateLocation(source);
        ValidateLocation(target);
        if (maxDeletes >= 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxDeletes);
        }

        List<string> args = [
            "sync", "--use-json-log", "--stats", "1s", "--stats-log-level", "NOTICE",
        ];
        if (maxDeletes >= 0)
        {
            args.Add("--max-delete");
            args.Add(maxDeletes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        args.Add("--");
        args.Add(source);
        args.Add(target);

        ProcessResult result = await RunAsync(
            args,
            null,
            cancellationToken,
            line =>
            {
                if (ParseStats(line) is RcloneSyncProgress progress)
                {
                    onProgress?.Invoke(progress);
                }
            });
        Ensure(result);
    }

    private static (string Action, string Path, long Size)? ParseSkipped(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("skipped", out JsonElement action) && root.TryGetProperty("object", out JsonElement path))
            {
                long size = root.TryGetProperty("size", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                return (action.GetString() ?? "", path.GetString() ?? "", size);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static RcloneSyncProgress? ParseStats(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            if (document.RootElement.TryGetProperty("stats", out JsonElement stats))
            {
                static long Get(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                return new RcloneSyncProgress(Get(stats, "bytes"), Get(stats, "totalBytes"), Get(stats, "transfers"), Get(stats, "totalTransfers"));
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    [GeneratedRegex("^(/|[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}:/)")]
    private static partial Regex LocationPattern();

    /// <summary>A directory or "remote:/path"; never something that could be read as an option.</summary>
    private static void ValidateLocation(string location)
    {
        if (!LocationPattern().IsMatch(location))
        {
            throw new ExternalToolException("location_invalid", "A location must be an absolute path or remote:/path.");
        }
    }

    private async Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, Action<string>? onLine, CancellationToken cancellationToken, Action<string>? onErrorLine = null)
    {
        List<string> all = [];
        if (_options.ConfigFile != null)
        {
            all.Add("--config");
            all.Add(_options.ConfigFile);
        }

        all.AddRange(arguments);
        IReadOnlyDictionary<string, string?>? environment = webDav == null ? null : await webDav.EnvironmentAsync(cancellationToken);
        return await runner.RunAsync(new ProcessSpec(_options.ExecutablePath, all, environment), onLine, onErrorLine, cancellationToken);
    }

    private static void ValidateRemote(string remote)
    {
        if (!RemoteNamePattern().IsMatch(remote))
        {
            throw new ExternalToolException("remote_invalid", "The remote name is not valid.");
        }
    }

    public async Task<bool> DirectoryExistsAsync(string spec, CancellationToken cancellationToken = default)
    {
        // A local path: just check the file system.
        if (!spec.Contains(':'))
        {
            return Directory.Exists(spec);
        }

        // A remote path: list the parent and look for the name.
        // rclone lsjson on a directory that has no subdirectories returns exit 3 "directory not found"
        // even when the directory itself exists, so we cannot list the target directly.
        // We list the parent with a trailing slash so the WebDAV backend finds the path correctly.
        int lastSlash = spec.LastIndexOf('/');
        string parent;
        string name;
        if (lastSlash < 0 || lastSlash == spec.IndexOf(':') + 1)
        {
            // spec is "remote:" or "remote:/" or "remote:/name" with the slash right after the colon.
            int colon = spec.IndexOf(':');
            parent = spec[..(colon + 1)] + "/";
            name = lastSlash >= 0 ? spec[(lastSlash + 1)..] : string.Empty;
        }
        else
        {
            parent = spec[..lastSlash] + "/";
            name = spec[(lastSlash + 1)..];
        }

        if (string.IsNullOrEmpty(name))
        {
            // spec is the root; just check the remote is reachable by listing it.
            ProcessResult root = await RunAsync(
                ["lsjson", "--max-depth", "1", "--contimeout", "15s", "--timeout", "30s", "--retries", "1", "--low-level-retries", "1", parent],
                null, cancellationToken);
            if (!root.Succeeded)
            {
                string rootErr = root.StandardError;
                if (rootErr.Contains("connection refused") || rootErr.Contains("no route to host") || rootErr.Contains("dial tcp") || rootErr.Contains("network unreachable"))
                    throw new ExternalToolException("rclone_failed", Clean(rootErr), root.ExitCode);
                return false;
            }
            return true;
        }

        ProcessResult result = await RunAsync(
            ["lsjson", "--max-depth", "1", "--contimeout", "15s", "--timeout", "30s", "--retries", "1", "--low-level-retries", "1", parent],
            null, cancellationToken);

        if (!result.Succeeded)
        {
            string err = result.StandardError;
            if (err.Contains("connection refused") || err.Contains("no route to host") || err.Contains("dial tcp") || err.Contains("network unreachable"))
                throw new ExternalToolException("rclone_failed", Clean(err), result.ExitCode);
            // Parent itself not found: the directory is definitely gone.
            return false;
        }

        RcloneJsonEntry[] entries = JsonSerializer.Deserialize(result.StandardOutput, RcloneJson.Default.RcloneJsonEntryArray) ?? [];
        return entries.Any(e => e.IsDir && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private void Ensure(ProcessResult result)
    {
        if (!result.Succeeded)
        {
            throw new ExternalToolException("rclone_failed", Clean(result.StandardError), result.ExitCode);
        }
    }

    private string Clean(string error)
    {
        string text = new SecretRedactor(webDav?.Secrets ?? []).Redact(error).Trim();
        return text.Length == 0 ? "rclone failed." : text;
    }
}
