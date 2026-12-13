using System.Text.Json;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class FnosScraperDeployServiceTests : IDisposable
{
    private readonly string runDir = Path.Combine(Path.GetTempPath(), $"lmm-fnos-scraper-{Guid.NewGuid():N}");

    [Fact]
    public async Task EnqueueActionValidatesInputsAndWritesBoundedRequest()
    {
        Directory.CreateDirectory(runDir);
        var service = new FnosScraperDeployService("/vol1/1000/@appdata/localmediamanager/data", runDir);
        Assert.True(service.IsSupported);

        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("shell", 18086, 8080, null), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("deploy", 80, 8080, null), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("deploy", 18086, 18086, null), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("deploy", 18086, 8080, "socks5://127.0.0.1:7890"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("deploy", 18086, 8080, "http://192.168.1.50:7890;id"), CancellationToken.None));

        FnosScraperDeployStatusDto queued = await service.EnqueueActionAsync(
            new FnosScraperDeployCommand("deploy", 18087, 8081, "http://192.168.1.50:7890"),
            CancellationToken.None);

        Assert.True(queued.Supported);
        Assert.Equal("queued", queued.State);
        Assert.Equal("deploy", queued.Action);
        Assert.Equal(18087, queued.AmanePort);
        Assert.Equal(8081, queued.MetaTubePort);

        string requestPath = Path.Combine(runDir, "scraper-deploy-request.json");
        Assert.True(File.Exists(requestPath));
        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(requestPath));
        Assert.Equal("deploy", doc.RootElement.GetProperty("action").GetString());
        Assert.Equal(18087, doc.RootElement.GetProperty("amanePort").GetInt32());
        Assert.Equal(8081, doc.RootElement.GetProperty("metaTubePort").GetInt32());
        Assert.Equal("http://192.168.1.50:7890", doc.RootElement.GetProperty("proxyUrl").GetString());
    }

    [Fact]
    public async Task GetStatusCombinesStatusSnapshotAndPrivateAmaneToken()
    {
        Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-deploy-status.json"), JsonSerializer.Serialize(new
        {
            projectName = "lmm-scraper",
            stackDir = "/vol1/@appdata/localmediamanager/scraper",
            composeExists = true,
            dockerAvailable = true,
            dockerVersion = "Docker 27",
            state = "succeeded",
            stage = "completed",
            action = "deploy",
            requestId = "req01",
            hostLanIp = "192.168.1.88",
            amanePort = 18086,
            metaTubePort = 8080,
            amaneExists = true,
            amaneRunning = true,
            amaneStatus = "running",
            amaneTokenReady = true,
            metaTubeExists = true,
            metaTubeRunning = true,
            metaTubeStatus = "running",
            javinizerPort = 8765,
            javinizerExists = false,
            javinizerRunning = false,
            javinizerStatus = "未创建",
            amaneImageExists = true,
            metaTubeImageExists = true,
            javinizerImageExists = false,
            composeOutdated = true,
            missingImages = new[] { "Javinizer" },
            missingServices = new[] { "Javinizer" },
            javinizerInitialized = true,
            javinizerTokenReady = true,
            configuredProxy = "",
            message = "running",
            error = "",
            updatedAt = 123456,
            lastFailure = new
            {
                state = "failed",
                stage = "failed",
                message = "第一次更新失败",
                error = "pull timeout",
                action = "pull",
                requestId = "failed-req",
                updatedAt = 123450,
                serviceDiagnostics = new Dictionary<string, string> { ["javinizer"] = "pull failed" },
            },
        }));
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-amane-token"), "token-abc-123\n");
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-javinizer-token"), "jvz-tok-456\n");

        var service = new FnosScraperDeployService("/vol1/1000/@appdata/localmediamanager/data", runDir);
        FnosScraperDeployStatusDto dto = await service.GetStatusAsync(false, CancellationToken.None);

        Assert.True(dto.Supported);
        Assert.Equal("succeeded", dto.State);
        Assert.Equal("http://192.168.1.88:18086/", dto.AmaneUrl);
        Assert.Equal("http://192.168.1.88:8080/", dto.MetaTubeUrl);
        Assert.Equal("http://192.168.1.88:8765/", dto.JavinizerUrl);
        Assert.True(dto.AmaneTokenReady);
        Assert.Equal("", dto.AmaneToken);
        Assert.True(dto.JavinizerTokenReady);
        Assert.Equal("", dto.JavinizerToken);
        (string amaneToken, string javinizerToken) = await service.ReadTokensAsync(CancellationToken.None);
        Assert.Equal("token-abc-123", amaneToken);
        Assert.Equal("jvz-tok-456", javinizerToken);
        Assert.True(dto.JavinizerInitialized);
        Assert.True(dto.ComposeOutdated);
        Assert.False(dto.JavinizerImageExists);
        Assert.Equal(["Javinizer"], dto.MissingImages);
        Assert.Equal(["Javinizer"], dto.MissingServices);
        Assert.NotNull(dto.LastFailure);
        Assert.Equal("pull timeout", dto.LastFailure!.Error);
        Assert.Equal("pull", dto.LastFailure.Action);
        Assert.Equal("pull failed", dto.LastFailure.ServiceDiagnostics!["javinizer"]);
    }

    [Fact]
    public async Task GetStatusOverlaysPendingRequestWhenStatusSnapshotBelongsToOlderRequest()
    {
        Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-deploy-status.json"), JsonSerializer.Serialize(new
        {
            projectName = "lmm-scraper",
            state = "succeeded",
            stage = "status-refreshed",
            action = "status",
            requestId = "old-status-req",
            hostLanIp = "192.168.1.88",
            amanePort = 18086,
            metaTubePort = 8080,
            updatedAt = 123456,
        }));

        var service = new FnosScraperDeployService("/vol1/1000/@appdata/localmediamanager/data", runDir);
        FnosScraperDeployStatusDto enqueued = await service.EnqueueActionAsync(
            new FnosScraperDeployCommand("deploy", 18088, 8082, ""),
            CancellationToken.None);
        Assert.Equal("queued", enqueued.State);

        FnosScraperDeployStatusDto polled = await service.GetStatusAsync(false, CancellationToken.None);
        Assert.Equal("queued", polled.State);
        Assert.Equal("deploy", polled.Action);
        Assert.Equal(enqueued.RequestId, polled.RequestId);
        Assert.Equal(18088, polled.AmanePort);
        Assert.Equal(8082, polled.MetaTubePort);
    }

    [Fact]
    public async Task NonFnosEnvironmentDisablesNasScraperDeploy()
    {
        var service = new FnosScraperDeployService(null, runDir);
        Assert.False(service.IsSupported);
        FnosScraperDeployStatusDto dto = await service.GetStatusAsync(true, CancellationToken.None);
        Assert.False(dto.Supported);
        await Assert.ThrowsAsync<ArgumentException>(() => service.EnqueueActionAsync(new FnosScraperDeployCommand("deploy"), CancellationToken.None));
    }

    public void Dispose()
    {
        try { Directory.Delete(runDir, recursive: true); } catch { }
    }
}
