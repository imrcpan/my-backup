using System.Net;
using System.Text.Json;
using Xunit;

namespace Backup.Server.Tests;

public sealed class WebDavDeviceApiTests : IDisposable
{
    private const string Password = "s3cret pa$$";

    private readonly ApiFactory _api = new();
    private readonly WebDavServer _server;

    public WebDavDeviceApiTests()
    {
        string served = Directory.CreateDirectory(Path.Combine(_api.Root, "served")).FullName;
        Directory.CreateDirectory(Path.Combine(served, "photos"));
        Directory.CreateDirectory(Path.Combine(served, "photos", "2026"));
        _server = new WebDavServer(served, "bob", Password);
    }

    public void Dispose()
    {
        _server.Dispose();
        _api.Dispose();
    }

    private string Body(string? password = Password, string? url = null, string user = "bob")
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", "nas");
            writer.WriteString("name", "NAS");
            writer.WriteString("kind", "WebDav");
            writer.WriteString("url", url ?? _server.Url);
            writer.WriteString("username", user);
            writer.WriteString("password", password);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public async Task A_server_is_added_and_its_password_is_saved_but_never_sent_back()
    {
        (HttpStatusCode status, JsonElement created) = await _api.Send("POST", "/api/devices", Body());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("WebDav", created.GetProperty("kind").GetString());
        Assert.Equal("bob", created.GetProperty("username").GetString());
        Assert.True(created.GetProperty("hasPassword").GetBoolean());
        Assert.DoesNotContain(Password, created.GetRawText());

        (_, JsonElement list) = await _api.Send("GET", "/api/devices");
        Assert.DoesNotContain(Password, list.GetRawText());
        Assert.Contains(Password, File.ReadAllText(Path.Combine(_api.Root, "data", "state.json")));
    }

    [Fact]
    public async Task An_empty_password_on_update_keeps_the_saved_one_so_the_server_stays_reachable()
    {
        await _api.Send("POST", "/api/devices", Body());

        (HttpStatusCode status, JsonElement updated) = await _api.Send("PUT", "/api/devices/nas", Body(password: "", user: "bob"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(updated.GetProperty("hasPassword").GetBoolean());
        Assert.Equal("ok", (await _api.Send("GET", "/api/devices/nas/status")).Body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_status_is_ok_with_the_right_password_and_unreachable_with_a_wrong_one_that_is_not_shown()
    {
        await _api.Send("POST", "/api/devices", Body());
        Assert.Equal("ok", (await _api.Send("GET", "/api/devices/nas/status")).Body.GetProperty("state").GetString());

        await _api.Send("PUT", "/api/devices/nas", Body(password: "wrong-one"));
        (_, JsonElement status) = await _api.Send("GET", "/api/devices/nas/status");

        Assert.Equal("unreachable", status.GetProperty("state").GetString());
        Assert.DoesNotContain("wrong-one", status.GetRawText());
    }

    [Fact]
    public async Task The_directories_of_the_server_are_listed_for_choosing_a_path()
    {
        await _api.Send("POST", "/api/devices", Body());

        (HttpStatusCode status, JsonElement top) = await _api.Send("GET", "/api/devices/nas/directories?path=/");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["photos"], top.EnumerateArray().Select(d => d.GetProperty("name").GetString()));

        (_, JsonElement inner) = await _api.Send("GET", "/api/devices/nas/directories?path=/photos");
        Assert.Equal("/photos/2026", inner[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Bad_addresses_user_names_and_missing_passwords_are_refused_with_codes()
    {
        Assert.Equal("device_url_invalid", (await _api.Send("POST", "/api/devices", Body(url: "ftp://x/"))).Body.GetProperty("code").GetString());
        Assert.Equal("device_url_invalid", (await _api.Send("POST", "/api/devices", Body(url: "http://u:p@x/"))).Body.GetProperty("code").GetString());
        Assert.Equal("device_username_invalid", (await _api.Send("POST", "/api/devices", Body(user: "a:b"))).Body.GetProperty("code").GetString());
        Assert.Equal("device_password_invalid", (await _api.Send("POST", "/api/devices", Body(password: null))).Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_object_on_the_server_must_be_encrypted()
    {
        await _api.Send("POST", "/api/devices", Body());
        string group = (await _api.Send("POST", "/api/groups", """{"name":"Media"}""")).Body.GetProperty("id").GetString()!;

        (HttpStatusCode status, JsonElement body) = await _api.Send("POST", $"/api/groups/{group}/objects", """{"deviceId":"nas","path":"/backup","encrypted":false}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("cloud_requires_encryption", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _api.Send("POST", $"/api/groups/{group}/objects", """{"deviceId":"nas","path":"/backup","encrypted":true,"password":"repo-pw"}""")).Status);
    }

    [Fact]
    public async Task Only_a_google_drive_can_be_signed_in_to()
    {
        await _api.Send("POST", "/api/devices", Body());
        Assert.Equal("device_not_cloud", (await _api.Send("POST", "/api/devices/nas/authorize")).Body.GetProperty("code").GetString());
    }
}
