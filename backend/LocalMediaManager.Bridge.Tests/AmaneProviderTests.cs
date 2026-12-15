using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class AmaneProviderTests
{
    [Fact]
    public async Task CandidateIsIdentifiedAsLocalAndTerminalOutcomeIsLoggedWithTaskId()
    {
        var logs = new List<string>();
        var debugLogs = new List<string>();
        var factory = new Factory((_, _) => Task.FromResult(Json("""
            {"id":41,"type":"scrape","status":"failed","payload":{"number":"ABP-933"},"error":"upstream detail omitted","result":{"type":"scrape","metadata_id":null,"outcomes":[{"site":"javbus","outcome":"failed","reason":"server_error","http_status":526,"detail":"sensitive payload"}]}}
            """)));
        var provider = new AmaneProvider(factory);
        MetadataProviderContext context = Context(logs, timeoutSeconds: 10, debugLogs);
        IReadOnlyList<MetadataSearchResult> candidates = await provider.SearchAsync("ABP-933", context, default);

        Assert.Single(candidates);
        Assert.Contains(logs, line => line.Contains("本地番号") && line.Contains("不是 Amane 远端搜索命中"));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidates[0], context, default);

        Assert.Null(metadata);
        Assert.Contains(logs, line => line.Contains("Amane") && line.Contains("未返回有效资料"));
        Assert.DoesNotContain(logs, line => line.Contains("TaskId=") || line.Contains("sensitive payload"));
        Assert.Contains(debugLogs, line => line.Contains("TaskId=41") && line.Contains("status=failed")
            && line.Contains("javbus:failed/server_error/HTTP526"));
        Assert.DoesNotContain(debugLogs, line => line.Contains("sensitive payload"));
    }

    [Fact]
    public async Task ValidTaskDetailIsMappedAndLoggedWithoutDroppingAmaneFields()
    {
        var logs = new List<string>();
        var debugLogs = new List<string>();
        var factory = new Factory((request, _) => Task.FromResult(Json(request.Method == HttpMethod.Post
            ? """{"id":52,"type":"scrape","status":"queued","payload":{"number":"ABP-933"},"result":null}"""
            : request.RequestUri!.AbsolutePath == "/api/tasks/52"
                ? """{"id":52,"type":"scrape","status":"done","payload":{"number":"ABP-933"},"result":{"type":"scrape","metadata_id":91,"outcomes":[{"site":"dmm","outcome":"ok","reason":null,"http_status":null}]}}"""
                : """{"metadata":{"id":91,"number":"ABP-933","title":"Title","actors":["Actor A"],"poster_urls":["https://img.example/poster.jpg"],"field_sources":{"title":"dmm"},"raw":{"dmm":{"number":"ABP-933"}}}}""")));
        var provider = new AmaneProvider(factory);
        MetadataProviderContext context = Context(logs, timeoutSeconds: 10, debugLogs);
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("ABP-933", context, default));

        ProviderMetadata metadata = Assert.IsType<ProviderMetadata>(await provider.GetMetadataAsync(candidate, context, default));

        Assert.Equal("Title", metadata.Title);
        Assert.Equal(new[] { "Actor A" }, metadata.Actors);
        Assert.Contains(metadata.Images, image => image.Type == "Poster");
        Assert.Contains(logs, line => line.Contains("Amane 已返回影片资料") && line.Contains("3 项有效信息"));
        Assert.DoesNotContain(logs, line => line.Contains("TaskId=") || line.Contains("metadata_id="));
        Assert.Contains(debugLogs, line => line.Contains("TaskId=52") && line.Contains("metadata_id=91") && line.Contains("fields=3"));
        Assert.Contains(debugLogs, line => line.Contains("dmm:ok/none"));
    }

    [Fact]
    public async Task EmptyAmaneOutcomeFallsThroughToMetaTube()
    {
        var logs = new List<string>();
        var debugLogs = new List<string>();
        var amane = new AmaneProvider(new Factory((_, _) => Task.FromResult(Json("""
            {"id":58,"type":"scrape","status":"failed","payload":{"number":"ABP-933"},"error":"未找到元数据","result":{"type":"scrape","metadata_id":null,"outcomes":[{"site":"dmm","outcome":"failed","reason":"no_usable_metadata","http_status":null}]}}
            """))));
        var metatube = new MetaTubeProvider(new Factory((request, _) => Task.FromResult(Json(
            request.RequestUri!.AbsolutePath.Contains("search", StringComparison.OrdinalIgnoreCase)
                ? """{"data":[{"provider":"DMM","id":"m1","number":"ABP-933","title":"Candidate"}]}"""
                : """{"data":{"provider":"DMM","id":"m1","number":"ABP-933","title":"MetaTube title","summary":"Plot","actors":["Actor A"],"genres":["Genre A"]}}"""))));
        var javBus = new JavBusProvider(new Factory((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var composite = new CompositeMetadataProvider(amane, metatube, javBus);
        MetadataProviderContext context = Context(logs, timeoutSeconds: 10, debugLogs) with {
            MetaTube = new MetaTubeSettingsDto(true, "http://metatube.test", 10, false, false, false, false),
        };
        MetadataSearchResult request = Assert.Single(await composite.SearchAsync("ABP-933", context, default));

        ProviderMetadata? metadata = await composite.GetMetadataAsync(request, context, default);

        Assert.Equal("MetaTube title", metadata?.Title);
        Assert.Contains(logs, line => line.Contains("Amane") && line.Contains("未查到该番号的有效资料"));
        Assert.Contains(debugLogs, line => line.Contains("Amane") && line.Contains("dmm:failed/no_usable_metadata"));
    }

    [Fact]
    public async Task SlowRemoteTaskTimesOutWithinBudgetAndDoesNotResubmit()
    {
        int posts = 0;
        int polls = 0;
        long? savedTaskId = null;
        var logs = new List<string>();
        var debugLogs = new List<string>();
        var factory = new Factory((request, cancellationToken) => {
            if (request.Method == HttpMethod.Post) {
                Interlocked.Increment(ref posts);
                return Task.FromResult(Json("""{"id":73,"type":"scrape","status":"running","payload":{"number":"259LUXU-714"},"result":null}"""));
            }
            if (request.RequestUri!.AbsolutePath == "/api/tasks/73") {
                int poll = Interlocked.Increment(ref polls);
                if (poll > 2)
                    return Task.FromResult(Json("""{"id":73,"type":"scrape","status":"done","payload":{"number":"259LUXU-714"},"result":{"type":"scrape","metadata_id":74,"outcomes":[{"site":"mgstage","outcome":"ok","reason":null,"http_status":null}]}}"""));
                if (poll > 1)
                    return WaitForCancellationAsync(cancellationToken);
                return Task.FromResult(Json("""{"id":73,"type":"scrape","status":"running","payload":{"number":"259LUXU-714"},"result":null}"""));
            }
            if (request.RequestUri.AbsolutePath == "/api/metadata/74")
                return Task.FromResult(Json("""{"metadata":{"id":74,"number":"259LUXU-714","title":"Title","raw":{"mgstage":{"number":"259LUXU-714"}}}}"""));
            throw new InvalidOperationException("Unexpected Amane request.");
        });
        var provider = new AmaneProvider(factory);
        MetadataProviderContext context = Context(logs, timeoutSeconds: 1, debugLogs) with {
            ReadAmaneRemoteTaskId = (_, _) => Task.FromResult(savedTaskId),
            SaveAmaneRemoteTaskId = (_, id, _) => { savedTaskId = id; return Task.CompletedTask; },
            ClearAmaneRemoteTaskId = _ => { savedTaskId = null; return Task.CompletedTask; },
        };
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("259LUXU-714", context, default));
        var timer = System.Diagnostics.Stopwatch.StartNew();

        TimeoutException error = await Assert.ThrowsAsync<TimeoutException>(() => provider.GetMetadataAsync(candidate, context, default));

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2.5), $"Provider exceeded budget: {timer.Elapsed}.");
        Assert.Equal(1, posts);
        Assert.Equal(73, savedTaskId);
        Assert.Contains("超时", error.Message);
        Assert.Contains(logs, line => line.Contains("等待超时") && line.Contains("避免重复提交"));
        Assert.Contains(debugLogs, line => line.Contains("TaskId=73") && line.Contains("stage=TaskPoll"));

        ProviderMetadata? resumed = await provider.GetMetadataAsync(candidate, context, default);
        Assert.Equal("Title", resumed?.Title);
        Assert.Equal(1, posts);
        Assert.Null(savedTaskId);
        Assert.Contains(logs, line => line.Contains("已续接先前的 Amane 同步任务"));
        Assert.Contains(debugLogs, line => line.Contains("TaskId=73"));
    }

    [Fact]
    public async Task StaleAmaneTaskIdIsClearedOnPolling404AndTerminalMismatch()
    {
        long? savedTaskId = 88;
        int clearCalls = 0;
        var logs = new List<string>();
        var provider = new AmaneProvider(new Factory((request, _) => {
            if (request.RequestUri!.AbsolutePath == "/api/tasks/88") {
                return Task.FromResult(Json("""{"id":88,"type":"scrape","status":"done","payload":{"number":"ABP-933"},"result":{"type":"scrape","metadata_id":900,"outcomes":[{"site":"dmm","outcome":"ok","reason":null,"http_status":null}]}}"""));
            }
            if (request.RequestUri.AbsolutePath == "/api/metadata/900") {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        }));
        MetadataProviderContext context = Context(logs, timeoutSeconds: 5) with {
            ReadAmaneRemoteTaskId = (_, _) => Task.FromResult(savedTaskId),
            SaveAmaneRemoteTaskId = (_, id, _) => { savedTaskId = id; return Task.CompletedTask; },
            ClearAmaneRemoteTaskId = _ => { savedTaskId = null; clearCalls++; return Task.CompletedTask; },
        };
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("ABP-933", context, default));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetMetadataAsync(candidate, context, default));
        Assert.Null(savedTaskId);
        Assert.Equal(1, clearCalls);
    }

    [Fact]
    public async Task NumericPrefixAcceptsStrippedNumberAndFallsBackAfterNoResult()
    {
        var logs = new List<string>();
        var submittedNumbers = new List<string>();
        var provider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/tasks") {
                string body = request.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                string num = doc.RootElement.GetProperty("number").GetString()!;
                submittedNumbers.Add(num);
                return Task.FromResult(Json(num == "865URKN-01402"
                    ? """{"id":101,"type":"scrape","status":"failed","payload":{"number":"865URKN-01402"},"error":"未找到","result":{"type":"scrape","metadata_id":null,"outcomes":[{"site":"dmm","outcome":"failed","reason":"no_usable_metadata"}]}}"""
                    : """{"id":102,"type":"scrape","status":"done","payload":{"number":"URKN-01402"},"result":{"type":"scrape","metadata_id":202,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            }
            if (request.RequestUri!.AbsolutePath == "/api/tasks/102") {
                return Task.FromResult(Json("""{"id":102,"type":"scrape","status":"done","payload":{"number":"URKN-01402"},"result":{"type":"scrape","metadata_id":202,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            }
            if (request.RequestUri.AbsolutePath == "/api/metadata/202") {
                return Task.FromResult(Json("""{"metadata":{"id":202,"number":"URKN-01402","title":"Fallback Hit","raw":{"dmm":{"number":"URKN-01402"}}}}"""));
            }
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        }));
        MetadataProviderContext context = Context(logs, timeoutSeconds: 5);
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("865URKN-01402", context, default));

        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);
        Assert.NotNull(metadata);
        Assert.Equal("Fallback Hit", metadata!.Title);
        Assert.Equal("URKN-01402", metadata.Code);
        Assert.Equal(["865URKN-01402", "URKN-01402"], submittedNumbers);
        Assert.Contains(logs, line => line.Contains("尝试回退番号：URKN-01402"));

        // Direct acceptance when Amane resolves 865URKN-01402 to canonical URKN-01402 in one call.
        var singleCallProvider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Json("""{"id":103,"type":"scrape","status":"done","payload":{"number":"865URKN-01402"},"result":{"type":"scrape","metadata_id":203,"outcomes":[{"site":"dmm","outcome":"ok"}]}}"""));
            return Task.FromResult(Json("""{"metadata":{"id":203,"number":"URKN-01402","title":"Direct Normalized Hit","raw":{"dmm":{"number":"URKN-01402"}}}}"""));
        }));
        MetadataSearchResult c2 = Assert.Single(await singleCallProvider.SearchAsync("865URKN-01402", context, default));
        ProviderMetadata? directMeta = await singleCallProvider.GetMetadataAsync(c2, context, default);
        Assert.Equal("Direct Normalized Hit", directMeta?.Title);
        Assert.Equal("URKN-01402", directMeta?.Code);
    }

    [Fact]
    public async Task OfficialSuffixFallbackWorksInBothDirectionsWithoutNumericOvermatch()
    {
        var logs = new List<string>();
        var submitted = new List<string>();
        var provider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/tasks") {
                string body = request.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                string number = doc.RootElement.GetProperty("number").GetString()!;
                submitted.Add(number);
                return Task.FromResult(Json(number == "IBW-647"
                    ? """{"id":201,"type":"scrape","status":"failed","payload":{"number":"IBW-647"},"error":"未找到","result":{"type":"scrape","metadata_id":null,"outcomes":[{"site":"dmm","outcome":"failed","reason":"no_usable_metadata"}]}}"""
                    : """{"id":202,"type":"scrape","status":"done","payload":{"number":"IBW-647Z"},"result":{"type":"scrape","metadata_id":302,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            }
            if (request.RequestUri!.AbsolutePath == "/api/tasks/202")
                return Task.FromResult(Json("""{"id":202,"type":"scrape","status":"done","payload":{"number":"IBW-647Z"},"result":{"type":"scrape","metadata_id":302,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            if (request.RequestUri.AbsolutePath == "/api/metadata/302")
                return Task.FromResult(Json("""{"metadata":{"id":302,"number":"IBW-647Z","title":"Suffix Hit","raw":{"dmm":{"number":"IBW-647Z"}}}}"""));
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        }));
        MetadataProviderContext context = Context(logs, timeoutSeconds: 5);
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("IBW-647", context, default));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);
        Assert.NotNull(metadata);
        Assert.Equal("Suffix Hit", metadata!.Title);
        Assert.Equal(["IBW-647", "IBW-647Z"], submitted);
        Assert.Contains(logs, line => line.Contains("尝试回退番号：IBW-647Z"));
        Assert.False(MovieNumberFallback.AreOfficialSuffixEquivalent("IBW-647", "IBW-6470"));
    }

    [Fact]
    public async Task OfficialSuffixFallbackCanStripSuffixWhenSourceOnlyHasBaseNumber()
    {
        var logs = new List<string>();
        var submitted = new List<string>();
        var provider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/tasks") {
                string body = request.Content!.ReadAsStringAsync().Result;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                string number = doc.RootElement.GetProperty("number").GetString()!;
                submitted.Add(number);
                return Task.FromResult(Json(number == "IBW-647Z"
                    ? """{"id":211,"type":"scrape","status":"failed","payload":{"number":"IBW-647Z"},"error":"未找到","result":{"type":"scrape","metadata_id":null,"outcomes":[{"site":"dmm","outcome":"failed","reason":"no_usable_metadata"}]}}"""
                    : """{"id":212,"type":"scrape","status":"done","payload":{"number":"IBW-647"},"result":{"type":"scrape","metadata_id":312,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            }
            if (request.RequestUri!.AbsolutePath == "/api/tasks/212")
                return Task.FromResult(Json("""{"id":212,"type":"scrape","status":"done","payload":{"number":"IBW-647"},"result":{"type":"scrape","metadata_id":312,"outcomes":[{"site":"dmm","outcome":"ok","reason":null}]}}"""));
            if (request.RequestUri.AbsolutePath == "/api/metadata/312")
                return Task.FromResult(Json("""{"metadata":{"id":312,"number":"IBW-647","title":"Base Hit","raw":{"dmm":{"number":"IBW-647"}}}}"""));
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        }));
        MetadataProviderContext context = Context(logs, timeoutSeconds: 5);
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("IBW-647Z", context, default));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);
        Assert.NotNull(metadata);
        Assert.Equal("Base Hit", metadata!.Title);
        Assert.Equal(["IBW-647Z", "IBW-647"], submitted);
        Assert.Contains(logs, line => line.Contains("尝试回退番号：IBW-647"));
    }

    [Fact]
    public async Task EmptyPosterUrlsFallsBackToThumbUrlsForFc2AndPreservesExplicitPosterUrls()
    {
        var logs = new List<string>();
        var context = Context(logs, timeoutSeconds: 5);

        // 1. poster_urls empty + thumb_urls present -> Poster falls back to thumb_urls, keeping Fanart and FallbackImages.
        var fc2ThumbFallbackProvider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Json("""{"id":301,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-4719763"},"result":{"type":"scrape","metadata_id":401,"outcomes":[{"site":"fc2club","outcome":"ok"}]}}"""));
            return Task.FromResult(Json("""{"metadata":{"id":401,"number":"FC2-PPV-4719763","title":"FC2 Sample","poster_urls":[],"thumb_urls":["/api/resources/fc2thumb","https://img.example/fc2-backup.jpg"],"raw":{"fc2club":{"number":"4719763"}}}}"""));
        }));
        MetadataSearchResult c1 = Assert.Single(await fc2ThumbFallbackProvider.SearchAsync("FC2-PPV-4719763", context, default));
        ProviderMetadata? m1 = await fc2ThumbFallbackProvider.GetMetadataAsync(c1, context, default);
        Assert.NotNull(m1);
        Assert.Contains(m1!.Images, i => i.Type == "Poster" && i.Url == "http://amane.test/api/resources/fc2thumb");
        Assert.Contains(m1.Images, i => i.Type == "Fanart" && i.Url == "http://amane.test/api/resources/fc2thumb");
        Assert.Contains(m1.FallbackImages!, i => i.Type == "Poster" && i.Url == "https://img.example/fc2-backup.jpg");
        Assert.Contains(m1.FallbackImages!, i => i.Type == "Fanart" && i.Url == "https://img.example/fc2-backup.jpg");

        // 2. explicit poster_urls non-empty -> Poster uses explicit URL, NOT overwritten by thumb_urls.
        var explicitPosterProvider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Json("""{"id":302,"type":"scrape","status":"done","payload":{"number":"ABP-933"},"result":{"type":"scrape","metadata_id":402,"outcomes":[{"site":"dmm","outcome":"ok"}]}}"""));
            return Task.FromResult(Json("""{"metadata":{"id":402,"number":"ABP-933","title":"Explicit","poster_urls":["https://img.example/explicit-poster.jpg"],"thumb_urls":["https://img.example/thumb.jpg"],"raw":{"dmm":{"number":"ABP-933"}}}}"""));
        }));
        MetadataSearchResult c2 = Assert.Single(await explicitPosterProvider.SearchAsync("ABP-933", context, default));
        ProviderMetadata? m2 = await explicitPosterProvider.GetMetadataAsync(c2, context, default);
        Assert.NotNull(m2);
        MetadataImage poster2 = Assert.Single(m2!.Images, i => i.Type == "Poster");
        Assert.Equal("https://img.example/explicit-poster.jpg", poster2.Url);
        Assert.Contains(m2.Images, i => i.Type == "Fanart" && i.Url == "https://img.example/thumb.jpg");

        // 3. poster_urls and thumb_urls both empty + fanart_urls present -> Poster falls back to fanart_urls.
        var fanartFallbackProvider = new AmaneProvider(new Factory((request, _) => {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Json("""{"id":303,"type":"scrape","status":"done","payload":{"number":"FC2-PPV-4719764"},"result":{"type":"scrape","metadata_id":403,"outcomes":[{"site":"fc2","outcome":"ok"}]}}"""));
            return Task.FromResult(Json("""{"metadata":{"id":403,"number":"FC2-PPV-4719764","title":"Fanart Fallback","poster_urls":[],"thumb_urls":[],"fanart_urls":["https://img.example/fanart.jpg"],"raw":{"fc2":{"number":"FC2-PPV-4719764"}}}}"""));
        }));
        MetadataSearchResult c3 = Assert.Single(await fanartFallbackProvider.SearchAsync("FC2-PPV-4719764", context, default));
        ProviderMetadata? m3 = await fanartFallbackProvider.GetMetadataAsync(c3, context, default);
        Assert.NotNull(m3);
        Assert.Contains(m3!.Images, i => i.Type == "Poster" && i.Url == "https://img.example/fanart.jpg");
        Assert.Contains(m3.Images, i => i.Type == "Fanart" && i.Url == "https://img.example/fanart.jpg");
    }

    [Fact]
    public async Task IncompleteCacheHitIsBypassedOnceWhenUserRetryAllowsIt()
    {
        var posts = new List<string>();
        int taskId = 60;
        var factory = new Factory(async (request, _) => {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/tasks") {
                string body = await request.Content!.ReadAsStringAsync();
                posts.Add(body);
                int id = taskId++;
                return Json("{\"id\":" + id + ",\"type\":\"scrape\",\"status\":\"queued\",\"payload\":{\"number\":\"ABP-933\"},\"result\":null}");
            }
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/tasks/", StringComparison.Ordinal)) {
                int id = int.Parse(request.RequestUri.AbsolutePath.Split('/').Last());
                int metadataId = id == 60 ? 900 : 901;
                string outcome = id == 60 ? "cache_hit" : "ok";
                return Json("{\"id\":" + id + ",\"type\":\"scrape\",\"status\":\"done\",\"payload\":{\"number\":\"ABP-933\"},\"result\":{\"type\":\"scrape\",\"metadata_id\":" + metadataId + ",\"outcomes\":[{\"site\":\"dmm\",\"outcome\":\"" + outcome + "\"}]}}");
            }
            if (request.RequestUri.AbsolutePath.Contains("/api/metadata/900")) {
                return Json("""{"metadata":{"id":900,"number":"ABP-933","title":"ABP-933","plot":"Only a plot"}}""");
            }
            return Json("""{"metadata":{"id":901,"number":"ABP-933","title":"Real Title","plot":"Plot","directors":["Director"],"maker":"Studio","series":"Series","runtime":120,"release":"2026-01-01","actors":["Actor"],"genres":["Genre"],"poster_urls":["https://img.example/poster.jpg"],"fanart_urls":["https://img.example/fanart.jpg"],"preview_urls":["https://img.example/preview.jpg"],"score":8,"score_max":10}}""");
        });
        var provider = new AmaneProvider(factory);
        MetadataProviderContext context = Context([], timeoutSeconds: 10) with {
            AllowIncompleteCacheBypass = true,
            ForceRefresh = false,
        };
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("ABP-933", context, default));

        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);

        Assert.NotNull(metadata);
        Assert.Equal("Real Title", metadata.Title);
        Assert.Equal(2, posts.Count);
        Assert.Contains("\"metadata\"", posts[0]);
        Assert.Contains("\"use_cache\":[]", posts[1]);
    }

    [Fact]
    public async Task AmaneFiltersMaleActorsAndSkipsMaleActorAvatars()
    {
        var fetchedActorIds = new List<long>();
        var factory = new Factory((request, _) => {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/tasks")
                return Task.FromResult(Json("{\"id\":71,\"type\":\"scrape\",\"status\":\"queued\",\"payload\":{\"number\":\"DEMO-501\"},\"result\":null}"));
            if (path == "/api/tasks/71")
                return Task.FromResult(Json("{\"id\":71,\"type\":\"scrape\",\"status\":\"done\",\"payload\":{\"number\":\"DEMO-501\"},\"result\":{\"type\":\"scrape\",\"metadata_id\":701,\"outcomes\":[{\"site\":\"javdb\",\"outcome\":\"ok\"}]}}"));
            if (path == "/api/metadata/701") {
                return Task.FromResult(Json("""
                    {
                      "metadata": {
                        "id": 701,
                        "number": "DEMO-501",
                        "title": "Sample Title",
                        "actors": ["Male CoStar", "Female Lead", "Unknown Gender Actor"],
                        "poster_urls": ["https://img.example/p.jpg"]
                      },
                      "actor_ids": {
                        "Male CoStar": 1001,
                        "Female Lead": 1002,
                        "Unknown Gender Actor": 1003
                      },
                      "actor_genders": {
                        "Male CoStar": "male",
                        "Female Lead": "female",
                        "Unknown Gender Actor": null
                      }
                    }
                    """));
            }
            if (path.StartsWith("/api/actors/", StringComparison.Ordinal)) {
                long id = long.Parse(path.Split('/').Last());
                fetchedActorIds.Add(id);
                return Task.FromResult(Json(id == 1002
                    ? """{"id":1002,"name":"Female Lead","gender":"female","image_urls":["https://img.example/female.jpg"]}"""
                    : """{"id":1003,"name":"Unknown Gender Actor","gender":null,"image_urls":["https://img.example/unknown.jpg"]}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var provider = new AmaneProvider(factory);
        MetadataProviderContext context = Context([], timeoutSeconds: 10);
        MetadataSearchResult candidate = Assert.Single(await provider.SearchAsync("DEMO-501", context, default));
        ProviderMetadata? metadata = await provider.GetMetadataAsync(candidate, context, default);

        Assert.NotNull(metadata);
        Assert.Equal(["Female Lead", "Unknown Gender Actor"], metadata!.Actors);
        Assert.DoesNotContain(1001L, fetchedActorIds);
        Assert.Equal([1002L, 1003L], fetchedActorIds);
        Assert.NotNull(metadata.ActorImages);
        Assert.DoesNotContain(metadata.ActorImages!, a => a.Name == "Male CoStar");
        Assert.Contains(metadata.ActorImages!, a => a.Name == "Female Lead" && a.ImageUrl == "https://img.example/female.jpg");
    }

    [Fact]
    public void MetadataTitlePolicyDetectsSuffixedCodePlaceholdersEvenWithoutPath()
    {
        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("DEMO-123_UNC", "DEMO-123"));
        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("DEMO-123-C", "DEMO-123"));
        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("DEMO-123-UC-4K", "DEMO-123"));
        Assert.True(MetadataTitlePolicy.IsPlaceholderTitle("DEMO-123_CD1", "DEMO-123"));
        Assert.False(MetadataTitlePolicy.IsPlaceholderTitle("DEMO-123 Real Movie Title", "DEMO-123"));
        Assert.False(MetadataTitlePolicy.IsPlaceholderTitle("A Genuine Story", "DEMO-123"));
    }

    [Fact]
    public async Task DeepRetryAppliesPacingAndAntiBotBackoffAndReportsQueueWait()
    {
        var recordedDelays = new List<TimeSpan>();
        var queueWaits = new List<TimeSpan>();
        int call = 0;
        var factory = new Factory((request, _) => {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/tasks") {
                int id = Interlocked.Increment(ref call);
                return Task.FromResult(Json($"{{\"id\":{id},\"type\":\"scrape\",\"status\":\"queued\",\"payload\":{{\"number\":\"DEMO-60{id}\"}},\"result\":null}}"));
            }
            if (path.StartsWith("/api/tasks/", StringComparison.Ordinal)) {
                int id = int.Parse(path.Split('/').Last());
                string outcome = id == 1
                    ? """[{"site":"javdb","outcome":"failed","reason":"cloudflare_challenge","http_status":403}]"""
                    : """[{"site":"dmm","outcome":"ok"}]""";
                string status = id == 1 ? "failed" : "done";
                string metaId = id == 1 ? "null" : "602";
                return Task.FromResult(Json($"{{\"id\":{id},\"type\":\"scrape\",\"status\":\"{status}\",\"payload\":{{\"number\":\"DEMO-60{id}\"}},\"result\":{{\"type\":\"scrape\",\"metadata_id\":{metaId},\"outcomes\":{outcome}}}}}"));
            }
            return Task.FromResult(Json("""{"metadata":{"id":602,"number":"DEMO-602","title":"Recovered Title"}}"""));
        });

        var provider = new AmaneProvider(factory, deepDelayAsync: (d, _) => { recordedDelays.Add(d); return Task.CompletedTask; });
        MetadataProviderContext context = Context([], timeoutSeconds: 10) with {
            DeepRetry = true,
            RecordQueueWait = queueWaits.Add,
        };
        MetadataSearchResult c1 = Assert.Single(await provider.SearchAsync("DEMO-601", context, default));
        Assert.Null(await provider.GetMetadataAsync(c1, context, default));
        Assert.Empty(recordedDelays); // First task starts immediately

        MetadataSearchResult c2 = Assert.Single(await provider.SearchAsync("DEMO-602", context, default));
        ProviderMetadata? m2 = await provider.GetMetadataAsync(c2, context, default);
        Assert.NotNull(m2);
        Assert.Single(recordedDelays);
        Assert.True(recordedDelays[0] >= TimeSpan.FromSeconds(2), $"Expected anti-bot backoff >= 2s, got {recordedDelays[0]}");
        Assert.NotEmpty(queueWaits);
    }

    private static MetadataProviderContext Context(List<string> logs, int timeoutSeconds, List<string>? debugLogs = null) => new(
        new MetaTubeSettingsDto(false, "http://metatube.test", 10, false, false, false, false),
        new JavBusSettingsDto(false, 0, "https://javbus.test", 10, 0, "", false, false)) {
            Amane = new AmaneSettingsDto(true, "http://amane.test", "", timeoutSeconds),
            ProviderLog = (_, message, _) => { logs.Add(message); return Task.CompletedTask; },
            ProviderDebugLog = debugLogs is null ? null : (_, message, _) => { debugLogs.Add(message); return Task.CompletedTask; },
        };

    private static async Task<HttpResponseMessage> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Unreachable.");
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) {
        Content = new StringContent(text, Encoding.UTF8, "application/json"),
    };

    private sealed class Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            response(request, cancellationToken);
    }
}
