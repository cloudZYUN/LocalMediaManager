using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LocalMediaManager.Migration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AccessLockHttpIntegrationTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lmm-http-lock-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<BridgeProgram>? _factory;

    public async Task InitializeAsync()
    {
        string web = Path.Combine(_root, "web");
        Directory.CreateDirectory(web);
        File.WriteAllText(Path.Combine(web, "index.html"), "<!doctype html><html><body>lmm</body></html>");
        string dataRoot = Path.Combine(_root, "data-root");
        Directory.CreateDirectory(dataRoot);
        Environment.SetEnvironmentVariable("LMM_NEXT_DATA_ROOT", dataRoot);
        Environment.SetEnvironmentVariable("LMM_DATA_ROOT", dataRoot);
        Environment.SetEnvironmentVariable("LMM_DATABASE_PATH", Path.Combine(dataRoot, "data", "LocalMediaManager.db"));
        Environment.SetEnvironmentVariable("LMM_CONFIG_DATABASE_PATH", Path.Combine(dataRoot, "config", "app_configs.sqlite"));
        Environment.SetEnvironmentVariable("LMM_BRIDGE_TOKEN", "http-test-session");
        Environment.SetEnvironmentVariable("LMM_WEB_ROOT", web);
        Environment.SetEnvironmentVariable("LMM_DESKTOP_TEST_MODE", "1");
        await MigrationCli.RunAsync(["init"]);
        string videoPath = Path.Combine(_root, "fixture.mp4");
        await File.WriteAllBytesAsync(videoPath, new byte[4096]);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(dataRoot, "data", "LocalMediaManager.db")}");
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand()) {
            command.CommandText = """
                INSERT INTO Libraries(Id,Name,CreatedAt,UpdatedAt) VALUES(1,'Fixture',datetime('now'),datetime('now'));
                INSERT INTO Movies(Id,Code,Title,CreatedAt,UpdatedAt) VALUES(1,'FIX-001','Fixture',datetime('now'),datetime('now'));
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt)
                VALUES(1,1,1,$path,$path,'fixture.mp4','.mp4',4096,'Video','Local',1,'Present',datetime('now'),datetime('now'));
                """;
            command.Parameters.AddWithValue("$path", videoPath);
            await command.ExecuteNonQueryAsync();
        }
        _factory = new WebApplicationFactory<BridgeProgram>();
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        foreach (string name in new[] { "LMM_NEXT_DATA_ROOT", "LMM_DATA_ROOT", "LMM_DATABASE_PATH", "LMM_CONFIG_DATABASE_PATH", "LMM_BRIDGE_TOKEN", "LMM_WEB_ROOT", "LMM_DESKTOP_TEST_MODE" })
            Environment.SetEnvironmentVariable(name, null);
        try { Directory.Delete(_root, true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ApiLockSpaAndCrossOriginTokenFlowStayJson()
    {
        // SEC-P0-1 regression: even when AccessLock is disabled (default), an unauthenticated
        // request with a bogus ?ticket= must NEVER bypass X-LMM-Session on stream or subtitle endpoints.
        using (HttpClient anon = _factory!.CreateClient()) {
            HttpResponseMessage bogusStream = await anon.GetAsync("/api/media/1/stream?ticket=bogus");
            Assert.Equal(HttpStatusCode.Unauthorized, bogusStream.StatusCode);
            HttpResponseMessage bogusSub = await anon.GetAsync("/api/media/1/cloud-subtitles/1/content?ticket=bogus");
            Assert.Equal(HttpStatusCode.Unauthorized, bogusSub.StatusCode);
            HttpResponseMessage anonStatus = await anon.GetAsync("/api/access-lock/status");
            Assert.Equal(HttpStatusCode.Unauthorized, anonStatus.StatusCode);
        }

        using HttpClient client = _factory!.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-LMM-Session", "http-test-session");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "http://tauri.localhost");
        HttpResponseMessage status = await client.GetAsync("/api/access-lock/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Contains("application/json", status.Content.Headers.ContentType?.MediaType ?? "");
        HttpResponseMessage missing = await client.GetAsync("/api/__missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("application/json", missing.Content.Headers.ContentType?.MediaType ?? "");
        Assert.Equal("API_NOT_FOUND", (await ReadJson(missing)).GetProperty("code").GetString());

        HttpResponseMessage configure = await client.PostAsJsonAsync("/api/access-lock/configure", new {
            password = "secret-123", confirmPassword = "secret-123", securityQuestion = "问题", securityAnswer = "答案",
        });
        Assert.Equal(HttpStatusCode.OK, configure.StatusCode);

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/settings/all");
        preflight.Headers.TryAddWithoutValidation("Origin", "http://tauri.localhost");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "X-LMM-Access-Token, X-LMM-Session");
        HttpResponseMessage preflightResponse = await client.SendAsync(preflight);
        Assert.True(preflightResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"preflight status={preflightResponse.StatusCode}");
        Assert.Equal("http://tauri.localhost", preflightResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("X-LMM-Access-Token", string.Join(",", preflightResponse.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);

        HttpResponseMessage lockedApi = await client.GetAsync("/api/movies");
        Assert.Equal(HttpStatusCode.Unauthorized, lockedApi.StatusCode);
        Assert.Equal("ACCESS_LOCKED", (await ReadJson(lockedApi)).GetProperty("code").GetString());
        HttpResponseMessage lockedImage = await client.GetAsync("/api/images/1/primary");
        Assert.Equal(HttpStatusCode.Unauthorized, lockedImage.StatusCode);
        ResourceAccessTicket ticket = _factory.Services.GetRequiredService<ResourceAccessTicketService>()
            .Issue(1, "stream", TimeSpan.FromMinutes(5), "video");
        HttpResponseMessage invalidTicket = await client.GetAsync("/api/media/1/stream?ticket=invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, invalidTicket.StatusCode);
        HttpResponseMessage missingTicket = await client.GetAsync("/api/media/1/stream");
        Assert.Equal(HttpStatusCode.Unauthorized, missingTicket.StatusCode);
        HttpResponseMessage stream = await client.GetAsync($"/api/media/1/stream?ticket={Uri.EscapeDataString(ticket.Token)}");
        Assert.True(stream.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent,
            $"stream status={stream.StatusCode} body={await stream.Content.ReadAsStringAsync()}");
        HttpResponseMessage spa = await client.GetAsync("/settings");
        Assert.Equal(HttpStatusCode.OK, spa.StatusCode);
        Assert.StartsWith("<!doctype html", await spa.Content.ReadAsStringAsync());

        HttpResponseMessage unlock = await client.PostAsJsonAsync("/api/access-lock/unlock", new { password = "secret-123", remember = false });
        Assert.Equal(HttpStatusCode.OK, unlock.StatusCode);
        string accessToken = (await ReadJson(unlock)).GetProperty("accessToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        HttpResponseMessage list = await client.GetAsync("/api/movies");
        Assert.NotEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/images/1/primary");
        listRequest.Headers.TryAddWithoutValidation("X-LMM-Access-Token", accessToken);
        HttpResponseMessage image = await client.SendAsync(listRequest);
        string imageBody = await image.Content.ReadAsStringAsync();
        Assert.True(image.StatusCode != HttpStatusCode.Unauthorized, $"image status={image.StatusCode} body={imageBody}");

        using var lockRequest = new HttpRequestMessage(HttpMethod.Post, "/api/access-lock/lock");
        lockRequest.Headers.TryAddWithoutValidation("X-LMM-Access-Token", accessToken);
        HttpResponseMessage locked = await client.SendAsync(lockRequest);
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        using var afterLock = new HttpRequestMessage(HttpMethod.Get, "/api/movies");
        afterLock.Headers.TryAddWithoutValidation("X-LMM-Access-Token", accessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(afterLock)).StatusCode);

        HttpResponseMessage reset = await client.PostAsJsonAsync("/api/access-lock/reset", new {
            securityAnswer = "答案", newPassword = "secret-456", confirmPassword = "secret-456",
        });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        string resetToken = (await ReadJson(reset)).GetProperty("accessToken").GetString()!;
        using var resetList = new HttpRequestMessage(HttpMethod.Get, "/api/movies");
        resetList.Headers.TryAddWithoutValidation("X-LMM-Access-Token", resetToken);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await client.SendAsync(resetList)).StatusCode);
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }
}
