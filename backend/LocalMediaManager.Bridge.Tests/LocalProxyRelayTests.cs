using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class LocalProxyRelayTests
{
    [Fact]
    public async Task LocalProxyRelayForwardsHttpAndSwitchesBetweenDirectAndManualProxyDynamically()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;

        using var upstreamProxy = new TcpListener(IPAddress.Loopback, 0);
        upstreamProxy.Start();
        int upstreamPort = ((IPEndPoint)upstreamProxy.LocalEndpoint).Port;

        var mode = new ProviderNetworkSettingsDto("Direct", "");
        using var relay = new LocalProxyRelayService(
            () => Task.FromResult(mode),
            bindAddress: IPAddress.Loopback,
            portOverride: 0,
            allowLoopbackTargetsForTests: true);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForListeningAsync(relay);

            // 1. Direct mode: relay forwards straight to origin
            Task originTask = ServeSingleHttpResponseAsync(origin, "DIRECT-ORIGIN-OK");
            string directResp = await SendRawHttpAsync(
                relay.ListeningPort,
                $"GET http://127.0.0.1:{originPort}/hello HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\n\r\n");
            await originTask;
            Assert.Contains("DIRECT-ORIGIN-OK", directResp);

            // 2. Hot-switch to Manual upstream proxy WITHOUT restarting the relay
            mode = new ProviderNetworkSettingsDto("Manual", $"http://127.0.0.1:{upstreamPort}", Username: "alice", Password: "secret");
            string? capturedProxyRequest = null;
            Task proxyTask = ServeSingleHttpResponseAsync(upstreamProxy, "UPSTREAM-PROXY-OK", req => capturedProxyRequest = req);
            string proxiedResp = await SendRawHttpAsync(
                relay.ListeningPort,
                $"GET http://127.0.0.1:{originPort}/via-proxy HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\n\r\n");
            await proxyTask;
            Assert.Contains("UPSTREAM-PROXY-OK", proxiedResp);
            Assert.NotNull(capturedProxyRequest);
            Assert.Contains($"GET http://127.0.0.1:{originPort}/via-proxy HTTP/1.1", capturedProxyRequest);
            string expectedBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret"));
            Assert.Contains($"Proxy-Authorization: Basic {expectedBasic}", capturedProxyRequest);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LocalProxyRelaySupportsHttpsConnectTunnel()
    {
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;

        using var relay = new LocalProxyRelayService(
            () => Task.FromResult(new ProviderNetworkSettingsDto("Direct", "")),
            bindAddress: IPAddress.Loopback,
            portOverride: 0,
            allowLoopbackTargetsForTests: true);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForListeningAsync(relay);
            Task echoTask = Task.Run(async () => {
                using TcpClient peer = await echo.AcceptTcpClientAsync();
                using NetworkStream stream = peer.GetStream();
                byte[] buf = new byte[64];
                int n = await stream.ReadAsync(buf);
                if (n > 0) await stream.WriteAsync(Encoding.UTF8.GetBytes("ECHO:" + Encoding.UTF8.GetString(buf, 0, n)));
            });

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, relay.ListeningPort);
            using NetworkStream stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{echoPort} HTTP/1.1\r\nHost: 127.0.0.1:{echoPort}\r\n\r\n"));

            byte[] headBuf = new byte[256];
            int headRead = await stream.ReadAsync(headBuf);
            string head = Encoding.ASCII.GetString(headBuf, 0, headRead);
            Assert.StartsWith("HTTP/1.1 200 Connection Established", head);

            await stream.WriteAsync(Encoding.UTF8.GetBytes("PING-TUNNEL"));
            byte[] replyBuf = new byte[256];
            int replyRead = await stream.ReadAsync(replyBuf);
            string reply = Encoding.UTF8.GetString(replyBuf, 0, replyRead);
            Assert.Equal("ECHO:PING-TUNNEL", reply);
            await echoTask;
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task LocalProxyRelayBlocksInternalTargetsAndPublicClients()
    {
        Assert.True(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Loopback));
        Assert.True(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Parse("172.18.0.2")));
        Assert.True(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Parse("192.168.1.50")));
        Assert.True(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Parse("10.0.0.5")));
        Assert.False(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(LocalProxyRelayService.IsAllowedClientAddress(IPAddress.Parse("1.1.1.1")));

        using var relay = new LocalProxyRelayService(
            () => Task.FromResult(new ProviderNetworkSettingsDto("Direct", "")),
            bindAddress: IPAddress.Loopback,
            portOverride: 0,
            allowLoopbackTargetsForTests: false);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            await WaitForListeningAsync(relay);
            string httpBlocked = await SendRawHttpAsync(
                relay.ListeningPort,
                "GET http://127.0.0.1:47831/health HTTP/1.1\r\nHost: 127.0.0.1:47831\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 403 Forbidden", httpBlocked);

            string connectBlocked = await SendRawHttpAsync(
                relay.ListeningPort,
                "CONNECT 192.168.1.1:443 HTTP/1.1\r\nHost: 192.168.1.1:443\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 403 Forbidden", connectBlocked);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task MetaTubeProviderLogsProxyDiagnosticHintAfterThreeConsecutiveEmptySearches()
    {
        bool returnFound = false;
        var provider = new MetaTubeProvider(new StubFactory(_ => returnFound
            ? new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("""{"data":[{"id":"abc123","provider":"FANZA","number":"ABC-123","title":"Sample"}]}""", Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NotFound)));

        var logs = new List<string>();
        var ctx = new MetadataProviderContext(
            new MetaTubeSettingsDto(true, "http://metatube.test/", 15, true, true, false, true),
            SettingsDefaults.JavBus) {
            ProviderLog = (_, msg, _) => { logs.Add(msg); return Task.CompletedTask; },
        };

        for (int i = 0; i < 3; i++)
            Assert.Empty(await provider.SearchAsync($"MISS-{100 + i}", ctx, CancellationToken.None));

        Assert.Equal(3, provider.ConsecutiveEmptySearches);
        Assert.Contains(logs, msg => msg.Contains("连续多次搜索返回空结果", StringComparison.Ordinal));

        returnFound = true;
        IReadOnlyList<MetadataSearchResult> found = await provider.SearchAsync("ABC-123", ctx, CancellationToken.None);
        Assert.Single(found);
        Assert.Equal(0, provider.ConsecutiveEmptySearches);
    }

    [Fact]
    public void JavinizerConfigSyncRoutesSystemAndLoopbackManualThroughRelayWhenConfigured()
    {
        Uri jvUri = new("http://127.0.0.1:8765/");
        const string relay = LocalProxyRelayService.DefaultContainerRelayUrl;

        var directTarget = JavinizerConfigSyncService.ResolveTargetProxy(new("Direct", ""), jvUri, relay);
        Assert.NotNull(directTarget);
        Assert.False(directTarget!.Enabled);

        var sysTarget = JavinizerConfigSyncService.ResolveTargetProxy(new("System", ""), jvUri, relay);
        Assert.NotNull(sysTarget);
        Assert.True(sysTarget!.Enabled);
        Assert.Equal(relay, sysTarget.Url);

        var loopbackManual = JavinizerConfigSyncService.ResolveTargetProxy(new("Manual", "http://127.0.0.1:7890"), jvUri, relay);
        Assert.NotNull(loopbackManual);
        Assert.True(loopbackManual!.Enabled);
        Assert.Equal(relay, loopbackManual.Url);

        var lanManual = JavinizerConfigSyncService.ResolveTargetProxy(new("Manual", "http://192.168.1.50:7890"), jvUri, relay);
        Assert.NotNull(lanManual);
        Assert.Equal("http://192.168.1.50:7890", lanManual!.Url);
    }

    private static async Task WaitForListeningAsync(LocalProxyRelayService relay)
    {
        for (int i = 0; i < 50 && !relay.IsListening; i++)
            await Task.Delay(20);
        Assert.True(relay.IsListening, "LocalProxyRelayService did not start listening in time.");
    }

    private static async Task ServeSingleHttpResponseAsync(TcpListener listener, string body, Action<string>? onRequest = null)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync();
        using NetworkStream stream = client.GetStream();
        byte[] buf = new byte[4096];
        int read = await stream.ReadAsync(buf);
        onRequest?.Invoke(Encoding.ASCII.GetString(buf, 0, read));
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        byte[] resp = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(resp);
        await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
    }

    private static async Task<string> SendRawHttpAsync(int port, string rawRequest)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(rawRequest));
        await stream.FlushAsync();
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buf)) > 0)
            ms.Write(buf, 0, read);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private sealed class StubFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(responder));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
