using System.Net.Sockets;
using System.Text;
using Syncloom.Sync;
using Xunit;

namespace Syncloom.Sync.Tests;

public class BrowserSignInTests
{
    private static async Task<string> Post(int port, string body)
    {
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /callback HTTP/1.1\r\nHost: x\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
        return await new StreamReader(s).ReadToEndAsync();
    }

    [Fact]
    public async Task Only_a_post_with_our_state_returns_the_token()
    {
        var url = new TaskCompletionSource<string>();
        var run = BrowserSignIn.RunAsync("https://sync.example.com/", "pending+token", "My PC", url.SetResult, CancellationToken.None);
        var link = await url.Task;
        Assert.StartsWith("https://sync.example.com/native/security-key#mode=login&token=pending%2Btoken&device=My%20PC&port=", link);
        var fields = link.Split('#')[1].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        var port = int.Parse(fields["port"]);

        using var idle = new TcpClient(); // a spare connection that sends nothing must not block the real one
        await idle.ConnectAsync("127.0.0.1", port);
        Assert.StartsWith("HTTP/1.1 403", await Post(port, "token=evil&state=wrong"));
        Assert.StartsWith("HTTP/1.1 200", await Post(port, $"token=a%2Bb&state={fields["state"]}"));
        Assert.Equal("a+b", await run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Cancelling_stops_the_wait()
    {
        using var cts = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BrowserSignIn.RunAsync("https://x", "t", "d", _ => { }, cts.Token));
    }
}
