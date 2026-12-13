using System.Diagnostics;
using LocalMediaManager.Bridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class SmartOrganizationHttpTests
{
    [Fact]
    public async Task ThreeStaggeredHttpRequestsReturnPendingDuringThirtySecondSharedBuild()
    {
        TaskCompletionSource<SmartOrganizationReportDto> shared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        app.MapGet("/api/smart-organization", (CancellationToken token) =>
            SmartOrganizationHttp.RespondAsync(() => shared.Task, token));
        await app.StartAsync();
        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
        try {
            Stopwatch total = Stopwatch.StartNew();
            for (int request = 0; request < 3; request++) {
                if (request > 0) {
                    TimeSpan wait = TimeSpan.FromSeconds(10 * request) - total.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                }
                Stopwatch timer = Stopwatch.StartNew();
                using HttpResponseMessage response = await client.GetAsync("/api/smart-organization");
                Assert.Equal(StatusCodes.Status202Accepted, (int)response.StatusCode);
                Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"request {request} took {timer.Elapsed.TotalMilliseconds:F0}ms");
            }
            TimeSpan remaining = TimeSpan.FromSeconds(30) - total.Elapsed;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
            shared.SetResult(new SmartOrganizationReportDto([], []));
            using HttpResponseMessage completed = await client.GetAsync("/api/smart-organization");
            Assert.Equal(StatusCodes.Status200OK, (int)completed.StatusCode);
        } finally {
            shared.TrySetResult(new SmartOrganizationReportDto([], []));
            await app.StopAsync();
        }
    }
}
