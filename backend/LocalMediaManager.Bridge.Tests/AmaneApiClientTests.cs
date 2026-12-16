using System.Net;
using System.Text;
using System.Text.Json;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AmaneApiClientTests
{
    private const string Queued = """{"id":7,"type":"scrape","status":"queued","payload":{"number":"FC2-PPV-2802445"},"result":null}""";
    private const string Done = """{"id":7,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-2802445"},"result":{"type":"scrape","metadata_id":31,"field_sources":{"title":"fc2","actors":"javdb"},"outcomes":[]}}""";

    [Theory]
    [InlineData("fc2_2802445", "FC2-PPV-2802445")]
    [InlineData("FC2 PPV 2802445", "FC2-PPV-2802445")]
    [InlineData("FC2-PPV-2802446", "FC2-PPV-2802446")]
    [InlineData("259LUXU-427", "259LUXU-427")]
    [InlineData("111815-01", "111815-01")]
    public void NumbersAreNormalizedWithoutTitleMatching(string input, string expected) =>
        Assert.Equal(expected, AmaneApiClient.NormalizeNumber(input));

    [Theory]
    [InlineData("FC2-PPV-2802445 similar title")]
    [InlineData("not a number")]
    [InlineData("LMM-CONTRACT-INVALID")]
    [InlineData("")]
    public void RejectsFreeText(string input) => Assert.Throws<ArgumentException>(() => AmaneApiClient.NormalizeNumber(input));

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task SubmissionUsesNumberOnlyAndExplicitCacheControl(bool force, int caches)
    {
        int submissions = 0;
        using var http = Client(async request => {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("http://amane.test/base/api/tasks", request.RequestUri!.AbsoluteUri);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(3, body.RootElement.EnumerateObject().Count());
            Assert.Equal("scrape", body.RootElement.GetProperty("type").GetString());
            Assert.Equal("FC2-PPV-2802445", body.RootElement.GetProperty("number").GetString());
            Assert.Equal(caches, body.RootElement.GetProperty("use_cache").GetArrayLength());
            submissions++;
            return Json(Queued);
        });
        var api = new AmaneApiClient(http, "http://amane.test/base", "test-token");
        Assert.Equal(7, (await api.SubmitScrapeAsync("fc2_2802445", force, default)).Id);
        Assert.Equal(1, submissions);
    }

    [Fact]
    public async Task BatchSubmissionPreservesOrderAndUsesBatchEndpoint()
    {
        using var http = Client(async request => {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/tasks/batch/submit", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            JsonElement submissions = body.RootElement.GetProperty("submissions");
            Assert.Equal(2, submissions.GetArrayLength());
            Assert.Equal("IPX-991", submissions[0].GetProperty("number").GetString());
            Assert.Equal("SSIS-001", submissions[1].GetProperty("number").GetString());
            return Json("{\"submitted\":2,\"task_ids\":[41,42],\"missing\":0,\"skipped\":0}");
        });
        var result = await new AmaneApiClient(http, "http://amane.test").SubmitScrapeBatchAsync(
            [("ipx_991", false), ("SSIS-001", true)], default);
        Assert.Equal(new[] { new AmaneBatchSubmission(41, "IPX-991"), new AmaneBatchSubmission(42, "SSIS-001") }, result);
    }

    [Fact]
    public async Task HealthAloneDoesNotCountAsAuthenticatedConnection()
    {
        using var http = Client(request => Task.FromResult(request.RequestUri!.AbsolutePath switch {
            "/api/health" => Json("""{"status":"ok","version":"0.22.0"}"""),
            "/openapi.json" => Json("""{"info":{"title":"Amane API"}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        }));
        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new AmaneApiClient(http, "http://amane.test").InspectAsync(default));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task AcceptsApiPrefixedOpenApiDocumentUsedByAmane024()
    {
        using var http = Client(request => Task.FromResult(request.RequestUri!.AbsolutePath switch {
            "/api/health" => Json("{\"status\":\"ok\",\"version\":\"0.24.1\"}"),
            "/openapi.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/api/openapi.json" => Json("{\"info\":{\"title\":\"Amane API\"}}"),
            "/api/tasks/schema" => Json("{\"$defs\":{\"ScrapeSubmission\":{\"properties\":{\"number\":{},\"use_cache\":{}}},\"ActorScrapeSubmission\":{\"properties\":{\"actor_id\":{}}}}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));

        AmaneConnection result = await new AmaneApiClient(http, "http://amane.test").InspectAsync(default);
        Assert.Equal("0.24.1", result.Version);
    }

    [Fact]
    public async Task AcceptsDocsOpenApiDocumentUsedByCurrentAmane024Deployments()
    {
        using var http = Client(request => {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(request.RequestUri!.AbsolutePath switch {
                "/api/health" => Json("{\"status\":\"ok\",\"version\":\"0.24.2\"}"),
                "/openapi.json" or "/api/openapi.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "/api/docs/openapi.json" => Json("{\"info\":{\"title\":\"Amane API\"}}"),
                "/api/tasks/schema" => Json("{\"$defs\":{\"ScrapeSubmission\":{\"properties\":{\"number\":{},\"use_cache\":{}}},\"ActorScrapeSubmission\":{\"properties\":{\"actor_id\":{}}}}}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        });

        AmaneConnection result = await new AmaneApiClient(http, "http://amane.test", "test-token").InspectAsync(default);
        Assert.Equal("0.24.2", result.Version);
    }

    [Fact]
    public async Task RejectsOldServiceEvenWhenHealthIsOk()
    {
        using var http = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/health"
            ? """{"status":"ok","version":"1"}""" : """{"info":{"title":"MDC-NG"}}""")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AmaneApiClient(http, "http://mdc.test").InspectAsync(default));
    }

    [Fact]
    public async Task PollsExactTaskThenReadsItsMetadataAndPreservesFieldEvidence()
    {
        var paths = new List<string>();
        using var http = Client(request => {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(paths[^1] switch {
                "/api/tasks" => Queued,
                "/api/tasks/7" => Done,
                "/api/metadata/31" => """{"metadata":{"id":31,"number":"FC2-PPV-2802445","title":"Title","field_sources":{"title":"fc2","actors":"javdb"},"poster_urls":["/api/resources/abc"],"raw":{"fc2":{"title":"Title"}}},"actor_ids":{"Actor":12}}""",
                _ => throw new InvalidOperationException("Unexpected request"),
            }));
        });
        var api = new AmaneApiClient(http, "http://amane.test");
        AmaneResult result = await api.WaitAsync(await api.SubmitScrapeAsync("FC2-2802445", false, default),
            TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(1), default);
        Assert.Equal("done", result.Status);
        Assert.Equal("fc2", result.Metadata!.Value.GetProperty("field_sources").GetProperty("title").GetString());
        Assert.Equal("/api/resources/abc", result.Metadata.Value.GetProperty("poster_urls")[0].GetString());
        Assert.Equal(12, result.Detail!.Value.GetProperty("actor_ids").GetProperty("Actor").GetInt64());
        Assert.Equal(new[] { "/api/tasks", "/api/tasks/7", "/api/metadata/31" }, paths);
    }

    [Theory]
    [InlineData("FC2-PPV-2802446", 31)]
    [InlineData("FC2-PPV-2802445", 32)]
    public async Task RejectsDifferentNumberOrMetadataId(string number, int id)
    {
        using var http = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/tasks/7" ? Done
            : JsonSerializer.Serialize(new { metadata = new { id, number } }))));
        var api = new AmaneApiClient(http, "http://amane.test");
        AmaneTask task = await api.ReadTaskAsync(7, "FC2-2802445", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.ReadResultAsync(task, default));
    }

    [Fact]
    public async Task RejectsWrongTaskIdentity()
    {
        using var http = Client(_ => Task.FromResult(Json(Queued.Replace("\"id\":7", "\"id\":8"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AmaneApiClient(http, "http://amane.test")
            .ReadTaskAsync(7, "FC2-2802445", default));
    }

    [Theory]
    [InlineData("no_usable_metadata", "no_result")]
    [InlineData("network", "failed")]
    [InlineData("server_error", "failed")]
    public async Task NoResultIsDistinctFromSourceFailure(string reason, string expected)
    {
        string failed = JsonSerializer.Serialize(new {
            id = 7, type = "scrape", status = "failed", payload = new { number = "FC2-PPV-2802445" },
            error = "未找到资料 test-token", result = new { type = "scrape", metadata_id = (long?)null,
                outcomes = new[] { new { outcome = "failed", reason } } },
        });
        using var http = Client(_ => Task.FromResult(Json(failed)));
        var api = new AmaneApiClient(http, "http://amane.test", "test-token");
        AmaneResult result = await api.ReadResultAsync(await api.ReadTaskAsync(7, "FC2-2802445", default), default);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Metadata);
        Assert.DoesNotContain("test-token", result.Error);
    }

    [Fact]
    public async Task TimeoutPreservesOriginalIdWithoutAnotherSubmission()
    {
        int posts = 0;
        using var http = Client(request => { if (request.Method == HttpMethod.Post) posts++; return Task.FromResult(Json(Queued)); });
        var api = new AmaneApiClient(http, "http://amane.test");
        var task = await api.SubmitScrapeAsync("FC2-2802445", false, default);
        var result = await api.WaitAsync(task, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(10), default);
        Assert.Equal("timed_out", result.Status);
        Assert.Equal(7, result.TaskId);
        Assert.Equal(1, posts);
    }

    [Fact]
    public async Task CancellationTargetsOnlyOwnedTaskIdAndDoesNotClaimCompletion()
    {
        using var http = Client(async request => {
            Assert.Equal("/api/tasks/batch", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("cancel", body.RootElement.GetProperty("action").GetString());
            Assert.Equal(7, body.RootElement.GetProperty("task_ids")[0].GetInt64());
            Assert.Single(body.RootElement.GetProperty("task_ids").EnumerateArray());
            return Json("""{"affected":1,"skipped":0,"missing":0}""");
        });
        await new AmaneApiClient(http, "http://amane.test").CancelAsync(7, default);
    }

    [Fact]
    public async Task FailedSubmissionIsNeverAutomaticallyRetried()
    {
        int calls = 0;
        using var http = Client(_ => { calls++; throw new HttpRequestException("offline"); });
        await Assert.ThrowsAsync<HttpRequestException>(() => new AmaneApiClient(http, "http://amane.test")
            .SubmitScrapeAsync("IPX-991", false, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DoneWithOnlyIdentityDoesNotCountAsScrapingSuccess()
    {
        using var http = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/tasks/7" ? Done
            : """{"metadata":{"id":31,"number":"FC2-PPV-2802445","title":"FC2-PPV-2802445","actors":[],"poster_urls":[]}}""")));
        var api = new AmaneApiClient(http, "http://amane.test");
        var result = await api.ReadResultAsync(await api.ReadTaskAsync(7, "FC2-2802445", default), default);
        Assert.Equal("no_result", result.Status);
        Assert.Null(result.Metadata);
    }

    [Fact]
    public async Task CallerCancellationStopsPollingWithoutResubmittingOrCancellingUnrelatedTasks()
    {
        int calls = 0;
        using var http = Client(_ => { calls++; return Task.FromResult(Json(Queued)); });
        var api = new AmaneApiClient(http, "http://amane.test");
        var task = await api.SubmitScrapeAsync("FC2-2802445", false, default);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.WaitAsync(task,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), cancellation.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RejectsSourceMismatchEvenWhenAggregateEchoesSubmittedNumber()
    {
        using var http = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/tasks/7" ? Done
            : """{"metadata":{"id":31,"number":"FC2-PPV-2802445","title":"A title","raw":{"fc2":{"number":"FC2-PPV-2802446"}}}}""")));
        var api = new AmaneApiClient(http, "http://amane.test");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await api.ReadResultAsync(await api.ReadTaskAsync(7, "FC2-2802445", default), default));
    }

    [Fact]
    public async Task AcceptsFc2PureDigitAndPpvSourceSnapshotNumbersButRejectsMismatch()
    {
        using var okHttp = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/tasks/7" ? Done
            : """{"metadata":{"id":31,"number":"FC2-PPV-2802445","title":"FC2 Valid","raw":{"fc2":{"number":"2802445"},"fc2ppvdb":{"number":"PPV-2802445"},"fc2club":{"number":"FC2-2802445"}}}}""")));
        var okApi = new AmaneApiClient(okHttp, "http://amane.test");
        AmaneTask task = await okApi.ReadTaskAsync(7, "FC2-PPV-2802445", default);
        AmaneResult okResult = await okApi.ReadResultAsync(task, default);
        Assert.Equal("done", okResult.Status);

        using var badHttp = Client(request => Task.FromResult(Json(request.RequestUri!.AbsolutePath == "/api/tasks/7" ? Done
            : """{"metadata":{"id":31,"number":"FC2-PPV-2802445","title":"FC2 Mismatch","raw":{"fc2":{"number":"2802446"}}}}""")));
        var badApi = new AmaneApiClient(badHttp, "http://amane.test");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await badApi.ReadResultAsync(await badApi.ReadTaskAsync(7, "FC2-PPV-2802445", default), default));

        Assert.False(AmaneApiClient.IsCompatibleResultNumber("2802445", "IPX-991"));
    }

    [Fact]
    public async Task ReadTaskAsync_RetriesTransientNetworkErrorAndSucceeds()
    {
        int calls = 0;
        using var http = Client(_ => {
            calls++;
            if (calls == 1)
                throw new HttpRequestException("An error occurred while sending the request.", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
            return Task.FromResult(Json(Done));
        });
        var api = new AmaneApiClient(http, "http://amane.test");
        AmaneTask task = await api.ReadTaskAsync(7, "FC2-2802445", default);
        Assert.Equal("done", task.Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AmaneProvider_DescribeError_UnwrapsInnerExceptionAndRedactsToken()
    {
        var inner = new IOException("The response ended prematurely for tok-secret-999");
        var outer = new HttpRequestException("An error occurred while sending the request.", inner);
        string text = AmaneProvider.DescribeError(outer, "tok-secret-999");
        Assert.Contains("The response ended prematurely", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-secret-999", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
    }

    private static HttpClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) => new(new Handler(handle));
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
