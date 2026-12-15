using System.Text.Json;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Batch2DeployTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-batch2-deploy-" + Guid.NewGuid().ToString("N"));

    public Batch2DeployTests()
    {
        Directory.CreateDirectory(root);
    }

    [Fact]
    public async Task FnosStatusExposesAmaneLogsRedactedAndRejectsRemovedJavinizer()
    {
        string runDir = Path.Combine(root, "run");
        Directory.CreateDirectory(runDir);
        string status = """
            {
              "projectName": "lmm-scraper",
              "stackDir": "/data/scraper",
              "composeExists": true,
              "dockerAvailable": true,
              "dockerVersion": "27.0",
              "state": "failed",
              "stage": "failed",
              "action": "deploy",
              "requestId": "abc",
              "hostLanIp": "192.168.10.21",
              "amanePort": 18086,
              "metaTubePort": 8080,
              "amaneRunning": false,
              "amaneStatus": "exited",
              "updatedAt": 1
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-deploy-status.json"), status);
        await File.WriteAllTextAsync(Path.Combine(runDir, "scraper-amane-logs.txt"),
            "line one token=secret-value\nline two password: hunter2\nline three\n");
        string staleJavinizerFile = Path.Combine(runDir, "scraper-javinizer-logs.txt");
        await File.WriteAllTextAsync(staleJavinizerFile, "legacy");

        var service = new FnosScraperDeployService("/host/data", runDir);
        service.CleanupLegacyJavinizerFiles();
        Assert.False(File.Exists(staleJavinizerFile));

        FnosScraperDeployStatusDto dto = await service.GetStatusAsync(false, CancellationToken.None);
        Assert.True(dto.Supported);
        Assert.False(dto.AmaneRunning);
        Assert.Equal("exited", dto.AmaneStatus);

        FnosScraperLogsDto logs = await service.GetLogsAsync("amane", 50, CancellationToken.None);
        Assert.Equal("amane", logs.Service);
        Assert.NotEmpty(logs.Lines);
        string joined = string.Join("\n", logs.Lines);
        Assert.DoesNotContain("secret-value", joined);
        Assert.DoesNotContain("hunter2", joined);
        Assert.Contains("<redacted>", joined);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetLogsAsync("javinizer", 50, CancellationToken.None));
    }

    [Fact]
    public async Task FnosLogsEndpointRejectsUnknownService()
    {
        var service = new FnosScraperDeployService("/host/data", Path.Combine(root, "run"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.GetLogsAsync("unknown", 50, CancellationToken.None));
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch { }
    }
}
