using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Syncloom.Sync;

/// <summary>
/// Sign in with a security key or passkey: the web app does the WebAuthn part in the user's browser and posts the
/// resulting device token back to a short-lived listener on the loopback address. The password stays in this process.
/// </summary>
public static class BrowserSignIn
{
    private const int MaxRequest = 16 * 1024;

    /// <summary>Does the server's web app know how to return to a local program? Older ones answer with the app's HTML.</summary>
    public static async Task<bool> SupportedAsync(string server)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            return (await http.GetStringAsync($"{server.TrimEnd('/')}/cli-signin.json")).Trim() == "{\"loopback\":1}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UriFormatException) { return false; }
    }

    /// <summary><paramref name="pending"/> is the server's token for "password accepted, second factor missing".</summary>
    public static async Task<string> RunAsync(string server, string pending, string device, Action<string> openBrowser, CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var fragment = $"mode=login&token={Uri.EscapeDataString(pending)}&device={Uri.EscapeDataString(device)}&port={port}&state={state}";
        openBrowser($"{server.TrimEnd('/')}/native/security-key#{fragment}");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var result = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        // each connection has its own task, because browsers open spare connections that never send anything
        _ = Task.Run(async () =>
        {
            while (!timeout.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(timeout.Token);
                _ = Task.Run(() => AnswerAsync(client, state, result, timeout.Token));
            }
        });
        Dictionary<string, string> fields;
        try { fields = await result.Task.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("No answer from the browser. Try again."); }
        finally { timeout.Cancel(); }

        if (fields.TryGetValue("error", out var error)) throw new InvalidOperationException($"Browser sign-in failed: {error}");
        return fields.TryGetValue("token", out var token) && token.Length > 0 ? token : throw new InvalidOperationException("The browser sent no token.");
    }

    private static async Task AnswerAsync(TcpClient client, string state, TaskCompletionSource<Dictionary<string, string>> result, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var data = new MemoryStream();
                var buffer = new byte[2048];
                string? body = null;
                while (body is null)
                {
                    var n = await stream.ReadAsync(buffer, ct);
                    if (n == 0) return;
                    data.Write(buffer, 0, n);
                    if (data.Length > MaxRequest) return;
                    body = CompletePost(data.ToArray());
                }
                var fields = body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                    .GroupBy(p => WebUtility.UrlDecode(p[0])).ToDictionary(g => g.Key, g => g.First().Length > 1 ? WebUtility.UrlDecode(g.First()[1]) : "");
                var ours = fields.TryGetValue("state", out var s) && s == state;
                var (status, message) = !ours ? ("403 Forbidden", "This request did not come from your sign-in.")
                    : fields.ContainsKey("error") ? ("200 OK", "Sign-in cancelled. You can close this tab.")
                    : ("200 OK", "Done. You can close this tab and return to Syncloom.");
                var page = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Syncloom</title><body style=\"font:18px system-ui;text-align:center;margin-top:20vh\">{message}");
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {page.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, ct);
                await stream.WriteAsync(page, ct);
                if (ours) result.TrySetResult(fields);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
        }
    }

    /// <summary>The body, once a whole `POST /callback` has arrived.</summary>
    internal static string? CompletePost(byte[] data)
    {
        var text = Encoding.Latin1.GetString(data); // one character per byte, so positions match Content-Length
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0 || !text.StartsWith("POST /callback ", StringComparison.Ordinal)) return null;
        foreach (var line in text[..end].Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Equals("content-length", StringComparison.OrdinalIgnoreCase) && int.TryParse(line[(colon + 1)..].Trim(), out var length))
                return length >= 0 && length <= text.Length - end - 4 ? text.Substring(end + 4, length) : null;
        }
        return null;
    }
}
