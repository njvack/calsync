using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Calsync.Core;

/// <summary>
/// The browser half of a desktop OAuth sign-in: listens on a random
/// loopback port, opens the sign-in page in the default browser, and waits
/// for the provider to redirect back with the code.
/// </summary>
/// <remarks>
/// This is a tiny HTTP server on a raw socket instead of HttpListener,
/// because HttpListener on Windows needs a URL reservation (admin) for
/// anything but <c>localhost</c>, and Google's redirect is <c>127.0.0.1</c>.
/// </remarks>
public sealed class LoopbackAuthenticator(Action<Uri> openBrowser) : IWebAuthenticator, IDisposable
{
    private readonly List<TcpListener> _listeners = [];

    /// <summary>How long to wait for the browser before giving up.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);

    public string RedirectUri(string redirectBase)
    {
        Stop();
        var v4 = new TcpListener(IPAddress.Loopback, 0);
        v4.Start();
        _listeners.Add(v4);
        var port = ((IPEndPoint)v4.LocalEndpoint).Port;
        // "localhost" may resolve to ::1 first, so listen there too when we can.
        try
        {
            var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
            v6.Start();
            _listeners.Add(v6);
        }
        catch (SocketException) { /* No IPv6, or the port is taken there; IPv4 still works. */ }
        return $"{redirectBase}:{port}";
    }

    public async Task<Uri> AuthenticateAsync(Uri authorizeUrl, CancellationToken ct)
    {
        if (_listeners.Count == 0) throw new InvalidOperationException("Call RedirectUri first.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            openBrowser(authorizeUrl);
            while (true)
            {
                using var client = await AcceptAsync(timeout.Token);
                var stream = client.GetStream();
                var target = await ReadRequestTargetAsync(stream, timeout.Token);
                // Browsers also ask for /favicon.ico and the like; wait for the redirect itself.
                if (target is null || !target.Contains("code=") && !target.Contains("error="))
                {
                    await RespondAsync(stream, 404, "Not found", timeout.Token);
                    continue;
                }
                await RespondAsync(stream, 200,
                    "<!doctype html><title>Calsync</title><body style=\"font-family:sans-serif\">"
                    + "<p>Signed in. You can close this tab and go back to Calsync.</p>", timeout.Token);
                return new Uri(new Uri("http://127.0.0.1/"), target);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NotConfiguredException("Sign-in timed out waiting for the browser.");
        }
        finally
        {
            Stop();
        }
    }

    private readonly Dictionary<TcpListener, Task<TcpClient>> _pending = [];

    /// <summary>The next connection on any of the listeners.</summary>
    private async Task<TcpClient> AcceptAsync(CancellationToken ct)
    {
        foreach (var l in _listeners)
            if (!_pending.ContainsKey(l)) _pending[l] = l.AcceptTcpClientAsync(ct).AsTask();
        var done = await Task.WhenAny(_pending.Values);
        var listener = _pending.First(p => p.Value == done).Key;
        _pending.Remove(listener);
        return await done;
    }

    private void Stop()
    {
        foreach (var l in _listeners) l.Stop();
        _listeners.Clear();
        _pending.Clear();
    }

    /// <summary>Reads the request line (<c>GET /?code=… HTTP/1.1</c>) and returns its target.</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n") || text.Contains("\n\n"))
            {
                var parts = text.Split('\n', 2)[0].Trim().Split(' ');
                return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
            }
        }
        return null;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string body, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var reason = status == 200 ? "OK" : "Not Found";
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\n"
            + $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    public void Dispose() => Stop();
}
