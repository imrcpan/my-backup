using System.Diagnostics;
using SystemProcess = System.Diagnostics.Process;
using System.Net;
using System.Net.Sockets;

namespace Backup.Server.Tests;

/// <summary>A real WebDAV server with basic authentication (rclone serve webdav) over a temporary directory.</summary>
public sealed class WebDavServer : IDisposable
{
    private readonly SystemProcess _process;

    public WebDavServer(string root, string user, string password)
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Root = root;
        Url = $"http://127.0.0.1:{port}";
        ProcessStartInfo info = new("rclone")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in new[] { "serve", "webdav", root, "--addr", $"127.0.0.1:{port}", "--user", user, "--pass", password })
        {
            info.ArgumentList.Add(argument);
        }

        _process = SystemProcess.Start(info)!;
        // Both pipes are read to the end, so the server never blocks on a full pipe.
        _process.ErrorDataReceived += (_, _) => { };
        _process.OutputDataReceived += (_, _) => { };
        _process.BeginErrorReadLine();
        _process.BeginOutputReadLine();
        WaitUntilListening(port);
    }

    public string Root { get; }

    public string Url { get; }

    private static void WaitUntilListening(int port)
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using TcpClient client = new();
                client.Connect(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                Thread.Sleep(50);
            }
        }

        throw new InvalidOperationException("The WebDAV test server did not start.");
    }

    public void Dispose()
    {
        _process.Kill(true);
        _process.WaitForExit();
        _process.Dispose();
    }
}
