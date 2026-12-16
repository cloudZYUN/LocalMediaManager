using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

public sealed record ResourceAccessTicket(string Token, long ResourceId, DateTimeOffset ExpiresAt, string Purpose, string ResourceType, bool StreamRequested = false, string? StreamFilePath = null, string? StreamContentType = null);

public sealed class ResourceAccessTicketService : BackgroundService
{
    private static readonly TimeSpan ActiveStreamLifetime = TimeSpan.FromHours(12);
    internal static readonly TimeSpan DefaultImageLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinimumImageReuseLeadTime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, ResourceAccessTicket> tickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ResourceType, long ResourceId), string> activeImageTokens = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try {
            while (await timer.WaitForNextTickAsync(stoppingToken)) {
                try { PruneExpired(DateTimeOffset.UtcNow); }
                catch (Exception error) { Console.Error.WriteLine($"Resource ticket cleanup failed: {error.GetType().Name}"); }
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal int PruneExpired(DateTimeOffset now)
    {
        int removed = 0;
        foreach (KeyValuePair<string, ResourceAccessTicket> pair in tickets) {
            if (pair.Value.ExpiresAt <= now && tickets.TryRemove(pair.Key, out var expired)) {
                removed++;
                if (expired.Purpose is "image" or "subtitle")
                    activeImageTokens.TryRemove(new KeyValuePair<(string, long), string>((expired.ResourceType, expired.ResourceId), expired.Token));
            }
        }
        return removed;
    }

    internal int TicketCount => tickets.Count;

    public void InvalidateImage(string resourceType, long resourceId)
    {
        if (activeImageTokens.TryRemove((resourceType, resourceId), out string? token))
            tickets.TryRemove(token, out _);
    }

    public void InvalidateAll()
    {
        tickets.Clear();
        activeImageTokens.Clear();
    }

    /// <summary>Validates a resource ticket strictly against the exact resource ID,
    /// purpose, and resource type implied by the request path.</summary>
    public bool ValidateForRequestPath(string token, string path)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(path))
            return false;
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments switch
        {
            ["api", "images", string movieId, "primary" or "frame"]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "image", "movie"),
            ["api", "image-assets", string imageId, "content"]
                when long.TryParse(imageId, out long id)
                => Validate(token, id, "image", "asset"),
            ["api", "actors", string actorId, "image"]
                when long.TryParse(actorId, out long id)
                => Validate(token, id, "image", "actor"),
            ["api", "videos", string movieId, "seek-preview", "image"]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "image", "seek-preview"),
            ["api", "videos", string movieId, "subtitles", _, "content"]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "subtitle", "subtitle"),
            ["api", "media", string movieId, "cloud-subtitles", _, "content"]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "subtitle", "subtitle"),
            ["api", "videos", string movieId, "stream"]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "stream", "video"),
            ["api", "videos", string movieId, "stream", string fileName]
                when long.TryParse(movieId, out long id)
                && !fileName.Equals("hls", StringComparison.OrdinalIgnoreCase)
                => Validate(token, id, "stream", "video"),
            ["api", "videos", string movieId, "stream", "hls", _]
                when long.TryParse(movieId, out long id)
                => Validate(token, id, "stream", "video"),
            ["api", "videos", _, "media-files", string mediaFileId, "stream"]
                when long.TryParse(mediaFileId, out long id)
                => Validate(token, id, "stream", "video"),
            ["api", "videos", _, "media-files", string mediaFileId, "stream", string fileName]
                when long.TryParse(mediaFileId, out long id)
                && !fileName.Equals("hls", StringComparison.OrdinalIgnoreCase)
                => Validate(token, id, "stream", "video"),
            ["api", "videos", _, "media-files", string mediaFileId, "stream", "hls", _]
                when long.TryParse(mediaFileId, out long id)
                => Validate(token, id, "stream", "video"),
            ["api", "media", string mediaId, "stream"]
                when long.TryParse(mediaId, out long id)
                => Validate(token, id, "stream", "video"),
            ["api", "media", string mediaId, "stream", _]
                when long.TryParse(mediaId, out long id)
                => Validate(token, id, "stream", "video"),
            _ => false,
        };
    }

    public ResourceAccessTicket Issue(long resourceId, string purpose = "stream", TimeSpan? lifetime = null, string resourceType = "video")
    {
        if (resourceId <= 0) throw new ArgumentOutOfRangeException(nameof(resourceId));
        if (purpose is not ("stream" or "image" or "subtitle")) throw new ArgumentException("不支持的资源访问用途。", nameof(purpose));
        if (resourceType is not ("video" or "movie" or "asset" or "actor" or "seek-preview" or "subtitle")) throw new ArgumentException("不支持的资源类型。", nameof(resourceType));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan effectiveLifetime = lifetime ?? TimeSpan.FromMinutes(2);
        // Reuse an active read ticket for the same resource while enough lifetime
        // remains so browser disk cache and HTTP 304 stay hot across reloads/tabs.
        if (purpose is "image" or "subtitle" && effectiveLifetime > TimeSpan.Zero) {
            TimeSpan reuseThreshold = effectiveLifetime >= DefaultImageLifetime
                ? MinimumImageReuseLeadTime
                : TimeSpan.FromTicks(effectiveLifetime.Ticks / 3);
            if (activeImageTokens.TryGetValue((resourceType, resourceId), out string? existingToken)
                && tickets.TryGetValue(existingToken, out var existing)
                && existing.ExpiresAt - now >= reuseThreshold)
                return existing;
        }
        string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var ticket = new ResourceAccessTicket(token, resourceId, now.Add(effectiveLifetime), purpose, resourceType);
        tickets[token] = ticket;
        if (purpose is "image" or "subtitle" && effectiveLifetime > TimeSpan.Zero)
            activeImageTokens[(resourceType, resourceId)] = token;
        return ticket;
    }

    public bool Validate(string token, long resourceId, string purpose, string resourceType = "video")
    {
        if (string.IsNullOrWhiteSpace(token) || !tickets.TryGetValue(token, out var ticket)) return false;
        if (ticket.ExpiresAt <= DateTimeOffset.UtcNow) {
            tickets.TryRemove(token, out _);
            return false;
        }
        return ticket.ResourceId == resourceId && ticket.Purpose == purpose && ticket.ResourceType == resourceType;
    }

    public bool MarkStreamRequested(string token, long resourceId)
    {
        while (tickets.TryGetValue(token, out var ticket)) {
            if (ticket.ExpiresAt <= DateTimeOffset.UtcNow || ticket.ResourceId != resourceId
                || ticket.Purpose != "stream" || ticket.ResourceType != "video") return false;
            // The initial URL expires quickly if no player opens it. Once a
            // successful video response starts, later Range requests must stay
            // authorized for a long film or a pause/resume session.
            var renewed = ticket with { StreamRequested = true, ExpiresAt = DateTimeOffset.UtcNow.Add(ActiveStreamLifetime) };
            if (tickets.TryUpdate(token, renewed, ticket)) return true;
        }
        return false;
    }

    public bool WasStreamRequested(string token, long resourceId) =>
        Validate(token, resourceId, "stream")
        && tickets.TryGetValue(token, out var ticket)
        && ticket.StreamRequested;

    public bool TryGetStreamFile(string token, long resourceId, out string filePath, out string contentType)
    {
        if (Validate(token, resourceId, "stream")
            && tickets.TryGetValue(token, out var ticket)
            && !string.IsNullOrWhiteSpace(ticket.StreamFilePath)
            && !string.IsNullOrWhiteSpace(ticket.StreamContentType)) {
            filePath = ticket.StreamFilePath!;
            contentType = ticket.StreamContentType!;
            return true;
        }
        filePath = string.Empty;
        contentType = string.Empty;
        return false;
    }

    public void SetStreamFile(string token, long resourceId, string filePath, string contentType)
    {
        while (tickets.TryGetValue(token, out var ticket)) {
            if (ticket.ExpiresAt <= DateTimeOffset.UtcNow || ticket.ResourceId != resourceId
                || ticket.Purpose != "stream" || ticket.ResourceType != "video") return;
            var updated = ticket with { StreamFilePath = filePath, StreamContentType = contentType };
            if (tickets.TryUpdate(token, updated, ticket)) return;
        }
    }
}
