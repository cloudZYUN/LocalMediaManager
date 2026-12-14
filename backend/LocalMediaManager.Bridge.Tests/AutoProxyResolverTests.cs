using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AutoProxyResolverTests
{
    [Fact]
    public async Task Step1_DirectPreferredWhenReachable_AndSystemProxyNeverReturnsDestinationUri()
    {
        bool scannedPorts = false;
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(true, 42, "HTTP 204")),
            readSystemProxy: _ => new Uri("http://127.0.0.1:7897"),
            probeViaProxyAsync: (_, _, _) => Task.FromResult(new AutoProxyProbeOutcome(true, 80, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => { scannedPorts = true; return Task.FromResult<IReadOnlyList<Uri>>([]); });

        AutoProxyResolution resolved = await resolver.ResolveAsync(ProviderNetworkSettingsDto.Default, forceRefresh: true);
        Assert.Equal("Direct", resolved.EffectiveChannel);
        Assert.Null(resolved.ProxyUri);
        Assert.False(scannedPorts);

        // Regression for #115: SocketsHttpHandler receives IsBypassed=true and GetProxy=null (never destination URI)
        var proxy = new SystemResourceProxy(ProviderNetworkSettingsDto.Default, resolver: resolver);
        Uri javBus = new("https://www.javbus.com/");
        Assert.True(proxy.IsBypassed(javBus));
        Assert.Null(proxy.GetProxy(javBus));
    }

    [Fact]
    public async Task Step2_UsesSystemProxyWhenDirectFails()
    {
        Uri sysProxy = new("http://127.0.0.1:7897");
        bool scannedPorts = false;
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 200, "连接超时")),
            readSystemProxy: _ => sysProxy,
            probeViaProxyAsync: (uri, _, _) => Task.FromResult(new AutoProxyProbeOutcome(uri == sysProxy, 55, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => { scannedPorts = true; return Task.FromResult<IReadOnlyList<Uri>>([]); });

        AutoProxyResolution resolved = await resolver.ResolveAsync(
            new ProviderNetworkSettingsDto("System", "http://127.0.0.1:10809"),
            forceRefresh: true);

        Assert.Equal("SystemProxy", resolved.EffectiveChannel);
        Assert.Equal(sysProxy, resolved.ProxyUri);
        Assert.False(scannedPorts);
    }

    [Fact]
    public async Task Step3_UsesSavedFallbackManualProxyWhenDirectAndSystemProxyFail()
    {
        Uri savedManual = new("http://192.168.10.88:7890");
        bool scannedPorts = false;
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 200, "连接超时")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (uri, _, _) => Task.FromResult(new AutoProxyProbeOutcome(uri == savedManual, 70, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => { scannedPorts = true; return Task.FromResult<IReadOnlyList<Uri>>([]); });

        AutoProxyResolution resolved = await resolver.ResolveAsync(
            new ProviderNetworkSettingsDto("System", "http://192.168.10.88:7890", Username: "u1", Password: "p1"),
            forceRefresh: true);

        Assert.Equal("SavedManual", resolved.EffectiveChannel);
        Assert.Equal(savedManual, resolved.ProxyUri);
        Assert.NotNull(resolved.Credentials);
        Assert.False(scannedPorts);
    }

    [Fact]
    public async Task Step4_ScansLocalPortsFindsWorkingProxyAndAutoSavesThroughCoordinator()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lmm-autoproxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "LocalMediaManager.db");
        try
        {
            await CreateMinimalAppSettingsDbAsync(dbPath);
            var metadata = new MetadataProviderSettingsService(dbPath);
            var coordinator = new SettingsSaveCoordinator(
                dbPath, tempDir, Path.Combine(tempDir, "legacy.db"),
                metadata, new NfoService(dbPath, new MediaStoragePathResolver(dbPath, tempDir)), new PlaybackSettingsService(dbPath, Path.Combine(tempDir, "legacy.db")));

            Uri fakeWebApp = new("http://127.0.0.1:8081");
            Uri workingClash = new("http://127.0.0.1:7897");
            var resolver = new AutoProxyResolver(
                probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 200, "连接超时")),
                readSystemProxy: _ => null,
                probeViaProxyAsync: (uri, _, _) => Task.FromResult(new AutoProxyProbeOutcome(uri == workingClash, 45, uri == workingClash ? "HTTP 204" : "HTTP 404")),
                scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([fakeWebApp, workingClash]))
            {
                OnLocalProxyDetectedAsync = (detectedUrl, ct) => coordinator.SaveAutoDetectedProxyUrlAsync(detectedUrl, ct),
            };

            AutoProxyResolution resolved = await resolver.ResolveAsync(ProviderNetworkSettingsDto.Default, forceRefresh: true, allowAutoSave: true);

            Assert.Equal("DetectedLocalPort", resolved.EffectiveChannel);
            Assert.Equal("http://127.0.0.1:7897", resolved.DetectedLocalProxyUrl);
            Assert.True(resolved.AutoSavedToSettings);
            Assert.Equal(workingClash, resolved.ProxyUri);

            // Persisted cleanly via SettingsSaveCoordinator while keeping ProxyMode = "System"
            ProviderNetworkSettingsDto persisted = await metadata.ReadNetworkAsync();
            Assert.Equal("System", persisted.ProxyMode);
            Assert.Equal("http://127.0.0.1:7897", persisted.ProxyUrl);

            // Does NOT overwrite when user explicitly chose Direct or Manual
            await coordinator.SaveAsync((await coordinator.ReadAsync()) with {
                ProviderNetwork = new("Direct", "http://127.0.0.1:7897"),
            }, createMissingMediaStorageRoot: true);
            Assert.False(await coordinator.SaveAutoDetectedProxyUrlAsync("http://127.0.0.1:7890"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AllStepsFailed_FallsBackSafelyToDirectWithoutTunnelingToTargetHost()
    {
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 120, "超时")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (_, _, _) => Task.FromResult(new AutoProxyProbeOutcome(false, 50, "拒绝")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]));

        AutoProxyResolution resolved = await resolver.ResolveAsync(ProviderNetworkSettingsDto.Default, forceRefresh: true);
        Assert.Equal("Direct", resolved.EffectiveChannel);
        Assert.Null(resolved.ProxyUri);
        Assert.True(resolved.AllProbesFailed);

        var proxy = new SystemResourceProxy(ProviderNetworkSettingsDto.Default, resolver: resolver);
        Uri target = new("https://www.javbus.com/");
        Assert.True(proxy.IsBypassed(target));
        Assert.Null(proxy.GetProxy(target));
    }

    [Fact]
    public void NormalizeNetwork_AutoPrependsHttpAndPreservesFallbackUrlInSystemMode()
    {
        ProviderNetworkSettingsDto autoWithBareHost = MetadataProviderSettingsService.NormalizeNetwork(
            new("System", "127.0.0.1:7897"));
        Assert.Equal("System", autoWithBareHost.ProxyMode);
        Assert.Equal("http://127.0.0.1:7897", autoWithBareHost.ProxyUrl);

        ProviderNetworkSettingsDto manualWithBareHost = MetadataProviderSettingsService.NormalizeNetwork(
            new("Manual", "192.168.10.88:7890"));
        Assert.Equal("Manual", manualWithBareHost.ProxyMode);
        Assert.Equal("http://192.168.10.88:7890", manualWithBareHost.ProxyUrl);

        Assert.Throws<ArgumentException>(() => MetadataProviderSettingsService.NormalizeNetwork(
            new("System", "not-a-valid-proxy")));
    }

    [Fact]
    public async Task LocalProxyRelay_AutoModeUsesAutoProxyResolverDetectedPortDynamically()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;

        using var detectedProxy = new TcpListener(IPAddress.Loopback, 0);
        detectedProxy.Start();
        int detectedPort = ((IPEndPoint)detectedProxy.LocalEndpoint).Port;
        Uri detectedUri = new($"http://127.0.0.1:{detectedPort}");

        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 50, "blocked")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (uri, _, _) => Task.FromResult(new AutoProxyProbeOutcome(uri == detectedUri, 20, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([detectedUri]));

        using var relay = new LocalProxyRelayService(
            () => Task.FromResult(ProviderNetworkSettingsDto.Default),
            bindAddress: IPAddress.Loopback,
            portOverride: 0,
            allowLoopbackTargetsForTests: true,
            autoProxyResolver: resolver);
        await relay.StartAsync(CancellationToken.None);

        try
        {
            for (int i = 0; i < 50 && !relay.IsListening; i++) await Task.Delay(20);
            Assert.True(relay.IsListening);

            Task proxyTask = Task.Run(async () => {
                using TcpClient peer = await detectedProxy.AcceptTcpClientAsync();
                using NetworkStream stream = peer.GetStream();
                byte[] buf = new byte[4096];
                _ = await stream.ReadAsync(buf);
                byte[] body = Encoding.UTF8.GetBytes("AUTO-DETECTED-PORT-OK");
                byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            });

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, relay.ListeningPort);
            using NetworkStream stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET http://127.0.0.1:{originPort}/check HTTP/1.1\r\nHost: 127.0.0.1:{originPort}\r\n\r\n"));
            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = await stream.ReadAsync(buf)) > 0) ms.Write(buf, 0, n);
            await proxyTask;

            Assert.Contains("AUTO-DETECTED-PORT-OK", Encoding.UTF8.GetString(ms.ToArray()));
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SocketsHttpHandler_WithSystemResourceProxyInDirectFallback_DoesNotSendConnectTunnel()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;

        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 50, "timeout")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (_, _, _) => Task.FromResult(new AutoProxyProbeOutcome(false, 50, "none")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]));

        using var handler = new SocketsHttpHandler {
            UseProxy = true,
            Proxy = new SystemResourceProxy(ProviderNetworkSettingsDto.Default, resolver: resolver),
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) => {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        string? capturedFirstLine = null;
        Task serverTask = Task.Run(async () => {
            using TcpClient peer = await server.AcceptTcpClientAsync();
            using NetworkStream stream = peer.GetStream();
            byte[] buf = new byte[1024];
            int n = await stream.ReadAsync(buf);
            string req = Encoding.ASCII.GetString(buf, 0, n);
            capturedFirstLine = req.Split("\r\n")[0];
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"));
        });

        using HttpResponseMessage resp = await client.GetAsync($"http://public.example.test:{port}/direct-ok");
        await serverTask;

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        // Must be origin-form "GET /direct-ok", NOT proxy-form "GET http://public.example.test:..." or "CONNECT"
        Assert.StartsWith("GET /direct-ok HTTP/", capturedFirstLine);
    }

    [Fact]
    public async Task Step4_Layer2ExtraNativePortDiscoversNonStandardLocalProxy()
    {
        Uri customLocalProxy = new("http://127.0.0.1:24567");
        bool layer2Called = false;
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 80, "超时")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (uri, _, _) => Task.FromResult(new AutoProxyProbeOutcome(uri == customLocalProxy, 35, "HTTP 204")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]),
            scanExtraNativePortsAsync: (_, _) => {
                layer2Called = true;
                return Task.FromResult<IReadOnlyList<Uri>>([customLocalProxy]);
            });

        AutoProxyResolution resolved = await resolver.ResolveAsync(ProviderNetworkSettingsDto.Default, forceRefresh: true, allowAutoSave: false);

        Assert.True(layer2Called);
        Assert.Equal("DetectedLocalPort", resolved.EffectiveChannel);
        Assert.Equal("http://127.0.0.1:24567", resolved.DetectedLocalProxyUrl);
        Assert.False(resolved.AllProbesFailed);
        Assert.Equal("http://127.0.0.1:24567", resolver.LastEffectiveProxyUrl);
        Assert.False(resolver.LastAllProbesFailed);
    }

    [Fact]
    public void ReadLinuxDefaultGatewayIp_ParsesProcNetRouteAndFiltersPrivateIpv4()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lmm-route-{Guid.NewGuid():N}.txt");
        try
        {
            // 172.18.0.1 in little-endian hex = 010012AC
            File.WriteAllText(tempFile,
                "Iface\tDestination\tGateway\tFlags\tRefCnt\tUse\tMetric\tMask\tMTU\tWindow\tIRTT\n" +
                "eth0\t00000000\t010012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0\n" +
                "eth0\t000012AC\t00000000\t0001\t0\t0\t0\t0000FFFF\t0\t0\t0\n");

            string? gateway = AutoProxyResolver.ReadLinuxDefaultGatewayIp(tempFile);
            Assert.Equal("172.18.0.1", gateway);

            Assert.True(AutoProxyResolver.IsUsablePrivateLanIpv4("192.168.10.21"));
            Assert.True(AutoProxyResolver.IsUsablePrivateLanIpv4("10.0.0.5"));
            Assert.True(AutoProxyResolver.IsUsablePrivateLanIpv4("172.16.0.1"));
            Assert.False(AutoProxyResolver.IsUsablePrivateLanIpv4("127.0.0.1"));
            Assert.False(AutoProxyResolver.IsUsablePrivateLanIpv4("8.8.8.8"));
            Assert.False(AutoProxyResolver.IsUsablePrivateLanIpv4("example.com"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task FailureCatalog_ExplainsMissingProxyWhenAutoProbeFoundNoExternalRoute()
    {
        // Trigger Shared resolver's LastAllProbesFailed cleanly without touching network by validating via a fresh resolver
        var resolver = new AutoProxyResolver(
            probeDirectAsync: _ => Task.FromResult(new AutoProxyProbeOutcome(false, 120, "timeout")),
            readSystemProxy: _ => null,
            probeViaProxyAsync: (_, _, _) => Task.FromResult(new AutoProxyProbeOutcome(false, 50, "refused")),
            scanListeningPortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]),
            scanExtraNativePortsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([]));

        AutoProxyResolution failed = await resolver.ResolveAsync(ProviderNetworkSettingsDto.Default, forceRefresh: true, allowAutoSave: false);
        Assert.True(failed.AllProbesFailed);
        Assert.True(resolver.LastAllProbesFailed);
        Assert.True(failed.Status.AllProbesFailed);
        Assert.Contains("未检测到本机代理软件", failed.Status.Summary);
        Assert.True(AutoProxyResolver.WellKnownProxyPorts.Length >= 30);
    }

    private static async Task CreateMinimalAppSettingsDbAsync(string dbPath)
    {
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT PRIMARY KEY,
                ValueJson TEXT NOT NULL,
                ValueType TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }
}
