using System.Diagnostics;
using SystemProcess = System.Diagnostics.Process;
using System.Net;
using System.Net.Sockets;

namespace Backup.Infra.Tests;

/// <summary>A real WebDAV server with basic authentication (rclone serve webdav) over a temporary directory.</summary>
public sealed class WebDavServer : IDisposable
{
    private readonly string _user;
    private readonly string _password;
    private readonly int _port;
    private SystemProcess? _process;

    public WebDavServer(string root, string user, string password)
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Root = root;
        _user = user;
        _password = password;
        Url = $"http://127.0.0.1:{_port}";
        Start();
    }

    public string Root { get; }

    public string Url { get; }

    /// <summary>Starts the server again on the same address, as after a network or power failure.</summary>
    public void Start()
    {
        ProcessStartInfo info = new("rclone")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in new[] { "serve", "webdav", Root, "--addr", $"127.0.0.1:{_port}", "--user", _user, "--pass", _password, "--dir-cache-time", "0" })
        {
            info.ArgumentList.Add(argument);
        }

        _process = SystemProcess.Start(info)!;
        // Both pipes are read to the end, so the server never blocks on a full pipe.
        _process.ErrorDataReceived += (_, _) => { };
        _process.OutputDataReceived += (_, _) => { };
        _process.BeginErrorReadLine();
        _process.BeginOutputReadLine();
        WaitUntilListening(_port);
    }

    /// <summary>Ends the server at once, with the connections that are open, as a lost network does.</summary>
    public void Stop()
    {
        if (_process == null)
        {
            return;
        }

        _process.Kill(true);
        _process.WaitForExit();
        _process.Dispose();
        _process = null;
    }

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

    public void Dispose() => Stop();
}
