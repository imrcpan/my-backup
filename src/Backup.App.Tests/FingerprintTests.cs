using Backup.App.Planning;
using Backup.Core;
using Xunit;

namespace Backup.App.Tests;

public class FingerprintTests
{
    private static string Of(StorageDevice device) =>
        Fingerprint.Of([new StorageObject("o1", "nas", "/backup", true, "pw")], new Dictionary<string, StorageDevice> { ["nas"] = device });

    private static StorageDevice Dav(string url = "https://nas.example/dav", string user = "bob", string password = "secret") =>
        new StorageDevice("nas", "NAS", StorageDeviceKind.WebDav, Url: url, Username: user, Password: password).Validated();

    [Fact]
    public void The_same_server_gives_the_same_fingerprint()
    {
        Assert.Equal(Of(Dav()), Of(Dav()));
    }

    [Fact]
    public void A_plan_is_stale_when_the_address_the_user_or_the_password_of_a_server_changes()
    {
        string before = Of(Dav());
        Assert.NotEqual(before, Of(Dav(url: "https://other.example/dav")));
        Assert.NotEqual(before, Of(Dav(user: "alice")));
        Assert.NotEqual(before, Of(Dav(password: "changed")));
    }

    [Fact]
    public void The_password_is_not_readable_from_the_fingerprint()
    {
        Assert.DoesNotContain("secret", Of(Dav()));
    }
}
