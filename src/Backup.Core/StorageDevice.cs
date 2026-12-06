using System.Text.RegularExpressions;

namespace Backup.Core;

public enum StorageDeviceKind
{
    /// <summary>A directory tree of this computer.</summary>
    Local,

    /// <summary>A disk that is checked by its file system UUID before use.</summary>
    ExternalDisk,

    /// <summary>A cloud drive reached through an rclone remote.</summary>
    Rclone,

    /// <summary>A WebDAV server, reached with HTTP basic authentication through an rclone remote that the program defines itself.</summary>
    WebDav,
}

/// <summary>
/// Where data can live. It holds facts about the device only; whether
/// and how a path on it is encrypted belongs to a storage object.
/// </summary>
/// <param name="Id">Stable key used by backup groups. Unique.</param>
/// <param name="Name">Label shown to the user. Unique.</param>
/// <param name="Uuid">File system UUID, for an external disk.</param>
/// <param name="RcloneRemote">Name of the rclone remote, for a cloud drive. For a WebDAV server it is made from the id.</param>
/// <param name="Url">Address of the WebDAV server (http or https), without credentials.</param>
/// <param name="Username">User name of the basic authentication, for a WebDAV server.</param>
/// <param name="Password">Password of the basic authentication, for a WebDAV server. Never sent to the user interface.</param>
public sealed partial record StorageDevice(
    string Id,
    string Name,
    StorageDeviceKind Kind,
    string? Uuid = null,
    string? RcloneRemote = null,
    string? Url = null,
    string? Username = null,
    string? Password = null)
{
    public const string LocalId = "local";
    public const string GoogleDriveId = "gdrive";

    /// <summary>The data lives on another machine, reached through rclone, and must be encrypted.</summary>
    public bool IsRemote => Kind == StorageDeviceKind.Rclone || Kind == StorageDeviceKind.WebDav;

    public bool IsBuiltIn => Id == LocalId || Id == GoogleDriveId;

    public static StorageDevice Local { get; } = new(LocalId, "Local", StorageDeviceKind.Local);

    public static StorageDevice GoogleDrive { get; } =
        new(GoogleDriveId, "Google Drive", StorageDeviceKind.Rclone, RcloneRemote: "gdrive");

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,63}$")]
    private static partial Regex UuidPattern();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex RemotePattern();

    /// <summary>Returns a normalized copy, or throws <see cref="DomainException"/>.</summary>
    public StorageDevice Validated()
    {
        string id = Id.Trim();
        string name = Name.Trim();
        if (!IdPattern().IsMatch(id))
        {
            throw new DomainException("device_id_invalid", "The id must be 1-32 characters of a-z, 0-9, '_' or '-'.");
        }

        if (name.Length == 0 || name.Length > 64)
        {
            throw new DomainException("device_name_invalid", "The name must be 1-64 characters.");
        }

        string? uuid = Uuid?.Trim();
        string? remote = RcloneRemote?.Trim().TrimEnd(':');
        string? url = Kind == StorageDeviceKind.WebDav ? NormalizeUrl(Url) : null;
        string? username = Kind == StorageDeviceKind.WebDav ? Username?.Trim() : null;
        if (username?.Length == 0)
        {
            username = null;
        }

        switch (Kind)
        {
            case StorageDeviceKind.ExternalDisk when uuid == null || !UuidPattern().IsMatch(uuid):
                throw new DomainException("device_uuid_invalid", "An external disk needs a file system UUID.");
            case StorageDeviceKind.WebDav when url == null:
                throw new DomainException("device_url_invalid", "A WebDAV server needs an http or https address without a user name, a query or a fragment.");
            case StorageDeviceKind.WebDav when username == null || username.Length > 128 || username.Contains(':') || username.Any(char.IsControl):
                throw new DomainException("device_username_invalid", "A WebDAV server needs a user name of at most 128 characters, without ':'.");
            case StorageDeviceKind.WebDav when string.IsNullOrEmpty(Password) || Password.Length > 256 || Password.Any(char.IsControl):
                throw new DomainException("device_password_invalid", "A WebDAV server needs a password of at most 256 characters.");
            case StorageDeviceKind.Rclone when remote == null || !RemotePattern().IsMatch(remote):
                throw new DomainException("device_remote_invalid", "A cloud drive needs an rclone remote name.");
        }

        return this with
        {
            Id = id,
            Name = name,
            Uuid = Kind == StorageDeviceKind.ExternalDisk ? uuid : null,
            RcloneRemote = Kind switch
            {
                StorageDeviceKind.Rclone => remote,
                StorageDeviceKind.WebDav => WebDavRemoteName(id),
                _ => null,
            },
            Url = url,
            Username = username,
            Password = Kind == StorageDeviceKind.WebDav ? Password : null,
        };
    }

    /// <summary>
    /// The remote is defined by the program for each run, so its name only has to be unique and safe in the name of an
    /// environment variable; the hexadecimal id is both, whatever the id holds.
    /// </summary>
    public static string WebDavRemoteName(string id) => "dav" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(id));

    private static string? NormalizeUrl(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Host.Length == 0)
        {
            return null;
        }

        return uri.AbsoluteUri.TrimEnd('/');
    }
}
