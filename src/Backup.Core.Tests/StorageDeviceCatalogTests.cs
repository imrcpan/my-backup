using Xunit;

namespace Backup.Core.Tests;

public class StorageDeviceCatalogTests
{
    private static StorageDevice Disk(string id = "media", string name = "Media disk", string uuid = "1234-ABCD") =>
        new(id, name, StorageDeviceKind.ExternalDisk, Uuid: uuid);

    private static string CodeOf(Action action) => Assert.Throws<DomainException>(action).Code;

    [Fact]
    public void New_catalog_has_local_then_google_drive()
    {
        StorageDeviceCatalog catalog = new();
        Assert.Equal(["local", "gdrive"], catalog.Devices.Select(d => d.Id));
    }

    [Fact]
    public void Add_trims_and_keeps_the_device()
    {
        StorageDeviceCatalog catalog = new();
        StorageDevice added = catalog.Add(Disk(" media ", " Media disk ", " 1234-ABCD "));
        Assert.Equal("media", added.Id);
        Assert.Equal("Media disk", added.Name);
        Assert.Equal("1234-ABCD", added.Uuid);
        Assert.Same(added, catalog.Find("media"));
    }

    [Fact]
    public void Id_and_name_are_unique()
    {
        StorageDeviceCatalog catalog = new();
        catalog.Add(Disk());
        Assert.Equal("device_id_taken", CodeOf(() => catalog.Add(Disk(name: "Other"))));
        Assert.Equal("device_name_taken", CodeOf(() => catalog.Add(Disk(id: "other", name: "media DISK"))));
        Assert.Equal("device_name_taken", CodeOf(() => catalog.Add(Disk(id: "other", name: "Local"))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("has space")]
    [InlineData("-lead")]
    public void Bad_ids_are_rejected(string id)
    {
        Assert.Equal("device_id_invalid", CodeOf(() => new StorageDeviceCatalog().Add(Disk(id: id))));
    }

    [Fact]
    public void External_disk_needs_uuid_and_cloud_needs_remote()
    {
        StorageDeviceCatalog catalog = new();
        Assert.Equal("device_uuid_invalid", CodeOf(() => catalog.Add(new("d", "D", StorageDeviceKind.ExternalDisk))));
        Assert.Equal("device_remote_invalid", CodeOf(() => catalog.Add(new("c", "C", StorageDeviceKind.Rclone))));
        Assert.Equal("remote", catalog.Add(new("c", "C", StorageDeviceKind.Rclone, RcloneRemote: "remote:")).RcloneRemote);
    }

    [Fact]
    public void Update_may_replace_the_disk_but_keeps_the_id_for_built_ins()
    {
        StorageDeviceCatalog catalog = new();
        catalog.Add(Disk());
        catalog.Update("media", Disk(uuid: "FFFF-0000"));
        Assert.Equal("FFFF-0000", catalog.Find("media")!.Uuid);

        Assert.Equal("device_builtin", CodeOf(() => catalog.Update("local", StorageDevice.Local with { Id = "x" })));
        catalog.Update("gdrive", StorageDevice.GoogleDrive with { RcloneRemote = "mydrive" });
        Assert.Equal("mydrive", catalog.Find("gdrive")!.RcloneRemote);
    }

    [Fact]
    public void Built_in_devices_cannot_be_removed_but_others_can()
    {
        StorageDeviceCatalog catalog = new();
        catalog.Add(Disk());
        catalog.Remove("media");
        Assert.Null(catalog.Find("media"));
        Assert.Equal("device_builtin", CodeOf(() => catalog.Remove("local")));
        Assert.Equal("device_not_found", CodeOf(() => catalog.Remove("media")));
    }

    [Fact]
    public void Saved_devices_are_loaded_over_the_defaults()
    {
        StorageDeviceCatalog catalog = new([StorageDevice.GoogleDrive with { RcloneRemote = "mydrive" }, Disk()]);
        Assert.Equal(["local", "gdrive", "media"], catalog.Devices.Select(d => d.Id));
        Assert.Equal("mydrive", catalog.Find("gdrive")!.RcloneRemote);
    }

    private static StorageDevice Dav(string id = "nas", string url = "https://nas.example/dav/", string user = "bob", string? password = "secret") =>
        new(id, "NAS", StorageDeviceKind.WebDav, Url: url, Username: user, Password: password);

    [Fact]
    public void A_webdav_device_is_normalized_and_gets_a_remote_name_made_from_its_id()
    {
        StorageDevice added = new StorageDeviceCatalog().Add(Dav(url: " https://nas.example/dav/ ", user: " bob "));
        Assert.Equal("https://nas.example/dav", added.Url);
        Assert.Equal("bob", added.Username);
        Assert.Equal("secret", added.Password);
        Assert.Equal("dav6e6173", added.RcloneRemote);
        Assert.True(added.IsRemote);
        Assert.Null(added.Uuid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nas.example/dav")]
    [InlineData("ftp://nas.example/")]
    [InlineData("https://bob:pw@nas.example/")]
    [InlineData("https://nas.example/dav?x=1")]
    [InlineData("https://nas.example/dav#top")]
    public void A_webdav_address_must_be_http_or_https_without_credentials_query_or_fragment(string url) =>
        Assert.Equal("device_url_invalid", CodeOf(() => new StorageDeviceCatalog().Add(Dav(url: url))));

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    [InlineData("a\nb")]
    public void A_webdav_user_name_cannot_be_empty_or_hold_a_colon_or_a_control_character(string user) =>
        Assert.Equal("device_username_invalid", CodeOf(() => new StorageDeviceCatalog().Add(Dav(user: user))));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_new_webdav_device_needs_a_password(string? password) =>
        Assert.Equal("device_password_invalid", CodeOf(() => new StorageDeviceCatalog().Add(Dav(password: password))));

    [Fact]
    public void An_empty_password_on_update_keeps_the_saved_one_and_a_new_one_replaces_it()
    {
        StorageDeviceCatalog catalog = new();
        catalog.Add(Dav());
        Assert.Equal("secret", catalog.Update("nas", Dav(user: "alice", password: "")).Password);
        Assert.Equal("alice", catalog.Find("nas")!.Username);
        Assert.Equal("fresh", catalog.Update("nas", Dav(password: "fresh")).Password);
    }

    [Fact]
    public void A_device_of_another_kind_turned_into_webdav_must_bring_a_password_and_loses_the_other_fields()
    {
        StorageDeviceCatalog catalog = new();
        catalog.Add(Disk("nas", "NAS"));
        Assert.Equal("device_password_invalid", CodeOf(() => catalog.Update("nas", Dav(password: ""))));
        StorageDevice turned = catalog.Update("nas", Dav());
        Assert.Null(turned.Uuid);

        StorageDevice back = catalog.Update("nas", Disk("nas", "NAS"));
        Assert.Null(back.Url);
        Assert.Null(back.Password);
        Assert.Null(back.RcloneRemote);
    }
}
