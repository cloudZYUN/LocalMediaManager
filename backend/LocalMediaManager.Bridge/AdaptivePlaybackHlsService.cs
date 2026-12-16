using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalMediaManager.Bridge;

public sealed record PlaybackPlanDto(
    string Mode,
    double DurationSeconds,
    string? RepairReason,
    bool IsInterlaced,
    bool CanDirectPlay);

internal sealed record ProbeStreamDetails(
    double DurationSeconds,
    string? VideoCodec,
    string? PixFmt,
    string? FieldOrder,
    string? AudioCodec);

internal sealed partial class AdaptivePlaybackHlsService : IDisposable
{
    public const double SegmentDurationSeconds = 4.0;
    private const long MaxFullRemuxFileBytes = 256L * 1024 * 1024;
    private const int MaxPlanCacheEntries = 512;
    private const long MaxHlsCacheBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(3);

    private readonly FfmpegLocator locator;
    private readonly FfmpegPluginSettingsService pluginSettings;
    private readonly Mp4CttsRepairService mp4Repair;
    private readonly string cacheRoot;
    private readonly ConcurrentDictionary<string, CachedPlan> planCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HlsTranscodeSession> sessions = new(StringComparer.Ordinal);
    private readonly Timer cleanupTimer;

    private sealed record CachedPlan(PlaybackPlanDto Plan, ProbeStreamDetails? ProbeDetails);

    public AdaptivePlaybackHlsService(
        FfmpegLocator locator,
        FfmpegPluginSettingsService pluginSettings,
        Mp4CttsRepairService mp4Repair,
        string? hlsCacheRoot = null)
    {
        this.locator = locator;
        this.pluginSettings = pluginSettings;
        this.mp4Repair = mp4Repair;
        string baseTemp = !string.IsNullOrWhiteSpace(hlsCacheRoot)
            ? hlsCacheRoot
            : Path.GetTempPath();
        cacheRoot = Path.Combine(baseTemp, "lmm-hls");
        CleanupDirectorySafe(cacheRoot);
        cleanupTimer = new Timer(_ => SweepIdleSessions(), null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(45));
    }

    [GeneratedRegex(@"^(?:index\.m3u8|init\.mp4|seg-(?<idx>[0-9]{1,6})\.(?<ext>m4s|ts))$", RegexOptions.CultureInvariant)]
    internal static partial Regex AllowedAssetRegex();

    [GeneratedRegex(@"^(seg-[0-9]+\.ts)$", RegexOptions.CultureInvariant)]
    private static partial Regex RemuxSegmentLineRegex();

    internal static bool TryParseAssetName(string? asset, out string kind, out int segmentIndex, out string ext)
    {
        kind = string.Empty;
        segmentIndex = -1;
        ext = string.Empty;
        if (string.IsNullOrWhiteSpace(asset)) return false;
        Match m = AllowedAssetRegex().Match(asset);
        if (!m.Success) return false;
        if (asset == "index.m3u8") {
            kind = "playlist";
            return true;
        }
        if (asset == "init.mp4") {
            kind = "init";
            return true;
        }
        if (!int.TryParse(m.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0)
            return false;
        kind = "segment";
        segmentIndex = idx;
        ext = m.Groups["ext"].Value;
        return true;
    }

    public async Task<PlaybackPlanDto> ProbePlaybackPlanAsync(string videoPath, CancellationToken token)
    {
        var (plan, _) = await ProbeInternalAsync(videoPath, token);
        return plan;
    }

    private async Task<(PlaybackPlanDto Plan, ProbeStreamDetails? Details)> ProbeInternalAsync(string videoPath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            return (new("direct", 0, null, false, true), null);

        var fileInfo = new FileInfo(videoPath);
        if (!fileInfo.Exists)
            return (new("direct", 0, null, false, true), null);

        string fullPath = Path.GetFullPath(videoPath);
        string key = $"{fullPath}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}";
        if (planCache.TryGetValue(key, out CachedPlan? cached))
            return (cached.Plan, cached.ProbeDetails);

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        PlaybackPlanDto plan;
        ProbeStreamDetails? probeDetails = null;

        if (ext is ".mp4" or ".m4v" or ".mov") {
            Mp4InspectionResult inspected = mp4Repair.Inspect(fullPath);
            if (inspected.IsSupportedMp4) {
                string? normalizedVideoCodec = inspected.VideoCodecTag switch {
                    "avc1" or "avc3" => "h264",
                    "hvc1" or "hev1" => "hevc",
                    _ => inspected.VideoCodecTag,
                };
                string? normalizedAudioCodec = inspected.AudioCodecTag == "mp4a" ? "aac" : inspected.AudioCodecTag;
                probeDetails = new(
                    inspected.DurationSeconds,
                    normalizedVideoCodec,
                    "yuv420p",
                    inspected.IsInterlacedSps ? "tt" : "progressive",
                    normalizedAudioCodec);

                if (inspected.NeedsCttsRepair) {
                    plan = new("hls-mp4-ctts", inspected.DurationSeconds, "无损修复时间戳", false, true);
                } else if (inspected.IsInterlacedSps) {
                    plan = new("hls-transcode", inspected.DurationSeconds, "隔行反交错转码", true, false);
                } else if (inspected.VideoCodecTag is "avc1" or "avc3") {
                    if (inspected.AudioCodecTag is null or "mp4a") {
                        plan = new("direct", inspected.DurationSeconds, null, false, true);
                    } else {
                        plan = new("hls-transcode", inspected.DurationSeconds, "音频兼容切片流", false, false);
                    }
                } else if (inspected.VideoCodecTag is "hvc1" or "hev1" && inspected.AudioCodecTag is null or "mp4a") {
                    plan = new("direct", inspected.DurationSeconds, null, false, true);
                } else {
                    plan = new("hls-transcode", inspected.DurationSeconds, "兼容转码播放", false, false);
                }

                StorePlanCache(key, new(plan, probeDetails));
                return (plan, probeDetails);
            }
        }

        string effectiveInput = fullPath;
        if (ext == ".iso") {
            IsoFeatureDescriptor? isoFeature = IsoDiscStreamExtractor.TryExtractMainFeature(fullPath);
            if (isoFeature is null) {
                // Fallback: some .iso files are renamed MP4/MKV/TS/VOB streams or single-track images FFmpeg can demux directly.
                ProbeStreamDetails? directProbe = await RunFfprobeAsync(fullPath, token);
                if (directProbe is not null && directProbe.DurationSeconds > 0) {
                    bool isInterlaced = directProbe.FieldOrder is "tt" or "bb" or "tb" or "bt";
                    bool isBrowserH264 = string.Equals(directProbe.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(directProbe.PixFmt, "yuv420p", StringComparison.OrdinalIgnoreCase)
                        && !isInterlaced;
                    plan = isBrowserH264 && fileInfo.Length <= MaxFullRemuxFileBytes
                        ? new("hls-remux", directProbe.DurationSeconds, "ISO 直读视频流切片", false, true)
                        : new("hls-transcode", directProbe.DurationSeconds, isInterlaced ? "ISO 直读反交错转码" : "ISO 直读兼容转码", isInterlaced, false);
                    StorePlanCache(key, new(plan, directProbe));
                    return (plan, directProbe);
                }
                plan = new("direct", 0, "ISO 光盘镜像无法自动提取正片流（可能为加密盘或非标准光盘镜像），请使用外部播放器（如 PotPlayer / VLC）打开", false, false);
                StorePlanCache(key, new(plan, null));
                return (plan, null);
            }
            effectiveInput = IsoLoopbackRangeServer.Shared.Register(fullPath, isoFeature);
            probeDetails = await RunFfprobeAsync(effectiveInput, token);
            if (probeDetails is not null && probeDetails.DurationSeconds > 0) {
                bool isInterlaced = probeDetails.FieldOrder is "tt" or "bb" or "tb" or "bt";
                bool isBrowserH264 = string.Equals(probeDetails.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(probeDetails.PixFmt, "yuv420p", StringComparison.OrdinalIgnoreCase)
                    && !isInterlaced;
                if (isBrowserH264 && isoFeature.TotalLength <= MaxFullRemuxFileBytes) {
                    plan = new("hls-remux", probeDetails.DurationSeconds, $"ISO 正片直通切片（{isoFeature.DisplayName}）", false, true);
                } else {
                    plan = new(
                        "hls-transcode",
                        probeDetails.DurationSeconds,
                        isInterlaced ? $"ISO 正片反交错转码（{isoFeature.DisplayName}）" : $"ISO 正片兼容转码（{isoFeature.DisplayName}）",
                        isInterlaced,
                        false);
                }
            } else {
                plan = new("direct", 0, "ISO 光盘镜像无法解析视频轨道（可能为加密盘），请使用外部播放器（如 PotPlayer / VLC）打开", false, false);
            }
            StorePlanCache(key, new(plan, probeDetails));
            return (plan, probeDetails);
        }

        if (ext == ".webm") {
            plan = new("direct", 0, null, false, true);
            StorePlanCache(key, new(plan, null));
            return (plan, null);
        }

        probeDetails = await RunFfprobeAsync(fullPath, token);
        if (probeDetails is not null && probeDetails.DurationSeconds > 0) {
            bool isInterlaced = probeDetails.FieldOrder is "tt" or "bb" or "tb" or "bt";
            bool isBrowserH264 = string.Equals(probeDetails.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
                && string.Equals(probeDetails.PixFmt, "yuv420p", StringComparison.OrdinalIgnoreCase)
                && !isInterlaced;
            if (isBrowserH264 && fileInfo.Length <= MaxFullRemuxFileBytes) {
                plan = new("hls-remux", probeDetails.DurationSeconds, "无损重封装切片流", false, true);
            } else {
                plan = new(
                    "hls-transcode",
                    probeDetails.DurationSeconds,
                    isInterlaced ? "隔行反交错转码" : "兼容切片流",
                    isInterlaced,
                    false);
            }
        } else {
            plan = new("direct", probeDetails?.DurationSeconds ?? 0, null, false, true);
        }

        StorePlanCache(key, new(plan, probeDetails));
        return (plan, probeDetails);
    }

    private void StorePlanCache(string key, CachedPlan value)
    {
        if (planCache.Count >= MaxPlanCacheEntries) {
            foreach (string old in planCache.Keys.Take(128))
                planCache.TryRemove(old, out _);
        }
        planCache[key] = value;
    }

    public async Task ServeHlsAssetAsync(
        HttpContext context,
        string sessionKey,
        string videoPath,
        string asset,
        string? requestedMode,
        bool forceDeinterlace,
        CancellationToken token)
    {
        if (!TryParseAssetName(asset, out string kind, out int segIndex, out string segExt)) {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { code = "INVALID_HLS_ASSET", message = "无效的 HLS 资源路径。" }, token);
            return;
        }

        var (plan, details) = await ProbeInternalAsync(videoPath, token);
        bool explicitTranscode = string.Equals(requestedMode, "transcode", StringComparison.OrdinalIgnoreCase);
        string effectiveMode = explicitTranscode
            ? "hls-transcode"
            : plan.Mode == "direct"
                ? "hls-transcode"
                : plan.Mode;

        string querySuffix = BuildQuerySuffix(sessionKey, explicitTranscode, forceDeinterlace);

        if (effectiveMode == "hls-mp4-ctts" && (kind != "segment" || segExt == "m4s")) {
            Mp4HlsTrackIndex? mp4Index = mp4Repair.GetOrBuildIndex(videoPath);
            if (mp4Index is not null && mp4Index.Segments.Length > 0) {
                if (kind == "playlist") {
                    string m3u8 = mp4Repair.BuildPlaylist(mp4Index, querySuffix);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/vnd.apple.mpegurl";
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["X-LMM-Playback-Mode"] = "hls-mp4-ctts";
                    if (!HttpMethods.IsHead(context.Request.Method))
                        await context.Response.WriteAsync(m3u8, token);
                    return;
                }
                if (kind == "init") {
                    byte[] initBytes = mp4Repair.BuildInitSegment(mp4Index);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "video/mp4";
                    context.Response.ContentLength = initBytes.Length;
                    context.Response.Headers.CacheControl = "private, max-age=3600";
                    context.Response.Headers["X-LMM-Playback-Mode"] = "hls-mp4-ctts";
                    if (!HttpMethods.IsHead(context.Request.Method))
                        await context.Response.Body.WriteAsync(initBytes, token);
                    return;
                }
                if (segIndex >= 0 && segIndex < mp4Index.Segments.Length) {
                    byte[] segBytes = mp4Repair.BuildMediaSegment(mp4Index, segIndex, token);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "video/iso.segment";
                    context.Response.ContentLength = segBytes.Length;
                    context.Response.Headers.CacheControl = "private, max-age=3600";
                    context.Response.Headers["X-LMM-Playback-Mode"] = "hls-mp4-ctts";
                    context.Response.Headers["X-Accel-Buffering"] = "no";
                    if (!HttpMethods.IsHead(context.Request.Method))
                        await context.Response.Body.WriteAsync(segBytes, token);
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            effectiveMode = "hls-transcode";
            querySuffix = BuildQuerySuffix(sessionKey, explicitTranscode: true, forceDeinterlace);
        }

        if (kind == "init") {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string? ffmpegPath = await ResolveFfmpegExecutableAsync(token);
        if (ffmpegPath is null) {
            context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            await context.Response.WriteAsJsonAsync(new {
                code = "FFMPEG_NOT_FOUND",
                message = "未检测到 FFmpeg，请先在「设置 → 插件」安装 FFmpeg 后再使用兼容播放模式，或点击「外部打开」。",
            }, token);
            return;
        }

        string effectiveVideoInput = videoPath;
        if (Path.GetExtension(videoPath).Equals(".iso", StringComparison.OrdinalIgnoreCase)) {
            IsoFeatureDescriptor? isoFeature = IsoDiscStreamExtractor.TryExtractMainFeature(videoPath);
            if (isoFeature is not null) {
                effectiveVideoInput = IsoLoopbackRangeServer.Shared.Register(videoPath, isoFeature);
            } else if (details is null || details.DurationSeconds <= 0) {
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                await context.Response.WriteAsJsonAsync(new {
                    code = "ISO_EXTRACT_UNSUPPORTED",
                    message = "无法从该 ISO 光盘镜像自动提取正片流，请点击「外部打开」使用 PotPlayer 或 VLC 播放。",
                }, token);
                return;
            }
        }

        bool isMp4Container = Path.GetExtension(videoPath).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv";
        bool copyAudio = details?.AudioCodec is null || details.AudioCodec is "aac" or "mp3";

        if (effectiveMode == "hls-remux") {
            string? remuxDir = await EnsureFullRemuxReadyAsync(ffmpegPath, sessionKey, effectiveVideoInput, copyAudio, isMp4Container, token);
            if (remuxDir is not null) {
                if (kind == "playlist") {
                    string livePlaylist = await File.ReadAllTextAsync(Path.Combine(remuxDir, "live.m3u8"), token);
                    string rewritten = RewriteRemuxPlaylist(livePlaylist, querySuffix);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/vnd.apple.mpegurl";
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["X-LMM-Playback-Mode"] = "hls-remux";
                    if (!HttpMethods.IsHead(context.Request.Method))
                        await context.Response.WriteAsync(rewritten, token);
                    return;
                }

                string remuxSegPath = Path.Combine(remuxDir, $"seg-{segIndex}.ts");
                if (!File.Exists(remuxSegPath)) {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await ServeTsFileAsync(context, remuxSegPath, "hls-remux", token);
                return;
            }

            // Remux did not finish within budget: transparently degrade to 4.0s VOD transcode grid
            effectiveMode = "hls-transcode";
            querySuffix = BuildQuerySuffix(sessionKey, explicitTranscode: true, forceDeinterlace);
        }

        double duration = plan.DurationSeconds;
        if (duration <= 0) {
            details ??= await RunFfprobeAsync(effectiveVideoInput, token);
            duration = details?.DurationSeconds ?? 0;
        }
        if (duration <= 0) duration = SegmentDurationSeconds;

        int totalSegments = Math.Max(1, (int)Math.Ceiling(duration / SegmentDurationSeconds));
        if (kind == "playlist") {
            string playlist = BuildTsVodPlaylist(duration, querySuffix);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/vnd.apple.mpegurl";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-LMM-Playback-Mode"] = "hls-transcode";
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.WriteAsync(playlist, token);
            return;
        }

        if (segIndex < 0 || segIndex >= totalSegments) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (HttpMethods.IsHead(context.Request.Method)) {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "video/mp2t";
            context.Response.Headers["X-LMM-Playback-Mode"] = "hls-transcode";
            return;
        }

        bool deinterlace = plan.IsInterlaced || forceDeinterlace;
        string? segmentFilePath = await EnsureTsSegmentReadyAsync(
            ffmpegPath,
            sessionKey,
            effectiveVideoInput,
            segIndex,
            deinterlace,
            copyAudio,
            token);

        if (segmentFilePath is null || !File.Exists(segmentFilePath)) {
            if (!context.Response.HasStarted && !token.IsCancellationRequested) {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsJsonAsync(new {
                    code = "HLS_SEGMENT_FAILED",
                    message = "兼容分片生成失败，可尝试刷新或点击「外部打开」。",
                }, CancellationToken.None);
            }
            return;
        }

        await ServeTsFileAsync(context, segmentFilePath, "hls-transcode", token);
    }

    private static async Task ServeTsFileAsync(HttpContext context, string segmentFilePath, string modeHeader, CancellationToken token)
    {
        var segInfo = new FileInfo(segmentFilePath);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "video/mp2t";
        context.Response.ContentLength = segInfo.Length;
        context.Response.Headers.CacheControl = "private, max-age=300";
        context.Response.Headers["X-LMM-Playback-Mode"] = modeHeader;
        context.Response.Headers["X-Accel-Buffering"] = "no";
        if (HttpMethods.IsHead(context.Request.Method)) return;

        await using var fs = new FileStream(segmentFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await fs.CopyToAsync(context.Response.Body, token);
    }

    internal static string RewriteRemuxPlaylist(string rawM3u8, string querySuffix)
    {
        if (string.IsNullOrEmpty(querySuffix)) return rawM3u8;
        var sb = new StringBuilder(rawM3u8.Length + 512);
        foreach (string rawLine in rawM3u8.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) {
            string trimmed = rawLine.Trim();
            if (RemuxSegmentLineRegex().IsMatch(trimmed)) {
                sb.Append(trimmed).Append(querySuffix).Append('\n');
            } else {
                sb.Append(rawLine).Append('\n');
            }
        }
        return sb.ToString();
    }

    internal static string BuildTsVodPlaylist(double durationSeconds, string querySuffix)
    {
        double safeDur = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : SegmentDurationSeconds;
        int count = Math.Max(1, (int)Math.Ceiling(safeDur / SegmentDurationSeconds));
        int targetDuration = (int)Math.Ceiling(SegmentDurationSeconds);

        var sb = new StringBuilder(count * 40 + 200);
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");
        sb.AppendLine($"#EXT-X-TARGETDURATION:{targetDuration}");
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        for (int i = 0; i < count; i++) {
            double remaining = safeDur - (i * SegmentDurationSeconds);
            double segDur = Math.Clamp(remaining, 0.1, SegmentDurationSeconds);
            sb.Append("#EXTINF:")
              .Append(segDur.ToString("0.000000", CultureInfo.InvariantCulture))
              .AppendLine(",");
            sb.Append("seg-").Append(i).Append(".ts").AppendLine(querySuffix);
        }
        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    private static string BuildQuerySuffix(string sessionKey, bool explicitTranscode, bool forceDeinterlace)
    {
        var qsParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sessionKey))
            qsParts.Add($"ticket={Uri.EscapeDataString(sessionKey)}");
        if (explicitTranscode)
            qsParts.Add("mode=transcode");
        if (forceDeinterlace)
            qsParts.Add("deinterlace=1");
        return qsParts.Count > 0 ? "?" + string.Join("&", qsParts) : string.Empty;
    }

    internal static string[] BuildHlsFfmpegArguments(
        string videoPath,
        int startSegment,
        bool isRemux,
        bool deinterlace,
        bool copyAudio,
        bool useMp4ToAnnexB,
        int threadCount)
    {
        if (string.IsNullOrWhiteSpace(videoPath))
            throw new ArgumentException("视频文件路径不能为空。", nameof(videoPath));

        int safeStartSeg = isRemux ? 0 : Math.Max(0, startSegment);
        double startSec = safeStartSeg * SegmentDurationSeconds;
        int safeThreads = Math.Clamp(threadCount, 1, 16);

        var args = new List<string>(48) {
            "-hide_banner",
            "-loglevel", "error",
            "-fflags", "+genpts+discardcorrupt",
        };

        if (isRemux) {
            args.AddRange([
                "-i", videoPath,
                "-map", "0:v:0",
                "-map", "0:a:0?",
                "-sn",
                "-dn",
                "-c:v", "copy",
            ]);
            if (useMp4ToAnnexB)
                args.AddRange(["-bsf:v", "h264_mp4toannexb"]);
            if (copyAudio) {
                args.AddRange(["-c:a", "copy"]);
            } else {
                args.AddRange(["-c:a", "aac", "-ac", "2", "-b:a", "192k"]);
            }
            args.AddRange([
                "-f", "hls",
                "-hls_playlist_type", "vod",
                "-hls_time", SegmentDurationSeconds.ToString("0", CultureInfo.InvariantCulture),
                "-hls_list_size", "0",
                "-hls_flags", "independent_segments+temp_file",
                "-start_number", "0",
                "-hls_segment_filename", "seg-%d.ts",
                "live.m3u8",
            ]);
            return [.. args];
        }

        string ext = Path.GetExtension(videoPath).ToLowerInvariant();
        bool isUnindexedStream = ext is ".ts" or ".m2ts" or ".mts" or ".mpg" or ".mpeg" or ".vob";
        double preInputSeek = 0;
        double postInputSeek = 0;
        if (startSec > 0.01) {
            if (isUnindexedStream) {
                if (startSec > 10.0) {
                    preInputSeek = startSec - 10.0;
                    postInputSeek = 10.0;
                } else {
                    postInputSeek = startSec;
                }
            } else {
                preInputSeek = startSec;
            }
        }

        if (preInputSeek > 0.01) {
            args.Add("-ss");
            args.Add(preInputSeek.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.AddRange([
            "-i", videoPath,
        ]);

        if (postInputSeek > 0.01) {
            args.Add("-ss");
            args.Add(postInputSeek.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.AddRange([
            "-map", "0:v:0",
            "-map", "0:a:0?",
            "-sn",
            "-dn",
            "-avoid_negative_ts", "make_zero",
        ]);

        string vf = deinterlace
            ? "yadif=0:-1:1,scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p"
            : "scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p";
        args.AddRange([
            "-vf", vf,
            "-fps_mode", "vfr",
            "-c:v", "libx264",
            "-preset", "ultrafast",
            "-tune", "zerolatency",
            "-crf", "22",
            "-sc_threshold", "0",
            "-force_key_frames", $"expr:gte(t,n_forced*{SegmentDurationSeconds.ToString("0", CultureInfo.InvariantCulture)})",
            "-threads", safeThreads.ToString(CultureInfo.InvariantCulture),
            "-c:a", "aac", "-ac", "2", "-b:a", "192k",
            "-f", "segment",
            "-segment_format", "mpegts",
            "-segment_time", SegmentDurationSeconds.ToString("0", CultureInfo.InvariantCulture),
            "-segment_list", "live.m3u8",
            "-segment_list_type", "m3u8",
            "-segment_list_size", "0",
            "-segment_start_number", safeStartSeg.ToString(CultureInfo.InvariantCulture),
            "-segment_time_delta", "0.05",
            "-individual_header_trailer", "0",
            "-break_non_keyframes", "0",
            "-initial_offset", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "seg-%d.ts",
        ]);
        return [.. args];
    }

    private sealed class HlsTranscodeSession(string dir) : IDisposable
    {
        public string DirectoryPath { get; } = dir;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Process? Process { get; set; }
        public int StartSegment { get; set; } = -1;
        public DateTimeOffset LastAccessUtc { get; set; } = DateTimeOffset.UtcNow;

        public void KillProcess()
        {
            Process? p = Process;
            Process = null;
            if (p is null) return;
            try {
                if (!p.HasExited)
                    p.Kill(entireProcessTree: true);
            } catch { }
            p.Dispose();
        }

        public void Dispose()
        {
            KillProcess();
            Gate.Dispose();
        }
    }

    private async Task<string?> EnsureFullRemuxReadyAsync(
        string ffmpegPath,
        string sessionKey,
        string videoPath,
        bool copyAudio,
        bool isMp4Container,
        CancellationToken token)
    {
        string rawId = $"{sessionKey}|{videoPath}|remux";
        string sessionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawId))).ToLowerInvariant()[..24];
        string sessionDir = Path.Combine(cacheRoot, sessionHash);
        HlsTranscodeSession session = sessions.GetOrAdd(sessionHash, _ => {
            Directory.CreateDirectory(sessionDir);
            return new HlsTranscodeSession(sessionDir);
        });
        session.LastAccessUtc = DateTimeOffset.UtcNow;

        string playlistPath = Path.Combine(sessionDir, "live.m3u8");
        if (IsCompletedVodPlaylist(playlistPath))
            return sessionDir;

        Process? watchedProcess;
        await session.Gate.WaitAsync(token);
        try {
            session.LastAccessUtc = DateTimeOffset.UtcNow;
            if (IsCompletedVodPlaylist(playlistPath))
                return sessionDir;

            if (session.Process is null || session.Process.HasExited) {
                session.KillProcess();
                CleanupSessionSegments(sessionDir);
                EnforceTotalCacheBudget();

                string[] args = BuildHlsFfmpegArguments(
                    videoPath, startSegment: 0, isRemux: true, deinterlace: false,
                    copyAudio: copyAudio, useMp4ToAnnexB: isMp4Container, threadCount: 2);
                var psi = new ProcessStartInfo {
                    FileName = ffmpegPath,
                    WorkingDirectory = sessionDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = true,
                };
                foreach (string a in args) psi.ArgumentList.Add(a);

                Process? started = Process.Start(psi);
                if (started is null) return null;
                try { started.StandardInput.Close(); } catch { }
                _ = started.StandardError.ReadToEndAsync(CancellationToken.None);
                session.Process = started;
                session.StartSegment = 0;
            }
            watchedProcess = session.Process;
        } finally {
            session.Gate.Release();
        }

        long deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline) {
            token.ThrowIfCancellationRequested();
            if (IsCompletedVodPlaylist(playlistPath)) {
                session.LastAccessUtc = DateTimeOffset.UtcNow;
                return sessionDir;
            }
            if (watchedProcess is null || watchedProcess.HasExited) {
                if (IsCompletedVodPlaylist(playlistPath)) return sessionDir;
                break;
            }
            await Task.Delay(40, token);
        }

        // Timed out or failed: stop partial remux so subsequent transcode starts clean
        if (await session.Gate.WaitAsync(500, CancellationToken.None)) {
            try {
                if (!IsCompletedVodPlaylist(playlistPath)) {
                    session.KillProcess();
                    CleanupSessionSegments(sessionDir);
                }
            } finally {
                session.Gate.Release();
            }
        }
        return IsCompletedVodPlaylist(playlistPath) ? sessionDir : null;
    }

    private static bool IsCompletedVodPlaylist(string playlistPath)
    {
        try {
            if (!File.Exists(playlistPath)) return false;
            string text = File.ReadAllText(playlistPath);
            return text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);
        } catch {
            return false;
        }
    }

    private async Task<string?> EnsureTsSegmentReadyAsync(
        string ffmpegPath,
        string sessionKey,
        string videoPath,
        int segIndex,
        bool deinterlace,
        bool copyAudio,
        CancellationToken token)
    {
        string rawId = $"{sessionKey}|{videoPath}|transcode|{(deinterlace ? "d" : "p")}";
        string sessionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawId))).ToLowerInvariant()[..24];
        string sessionDir = Path.Combine(cacheRoot, sessionHash);
        HlsTranscodeSession session = sessions.GetOrAdd(sessionHash, _ => {
            Directory.CreateDirectory(sessionDir);
            return new HlsTranscodeSession(sessionDir);
        });
        session.LastAccessUtc = DateTimeOffset.UtcNow;

        string targetPath = Path.Combine(sessionDir, $"seg-{segIndex}.ts");
        if (IsSegmentCompleted(sessionDir, segIndex, session.Process))
            return targetPath;

        Process? watchedProcess;
        await session.Gate.WaitAsync(token);
        try {
            session.LastAccessUtc = DateTimeOffset.UtcNow;
            if (IsSegmentCompleted(sessionDir, segIndex, session.Process))
                return targetPath;

            int highestReady = GetHighestReadySegment(sessionDir);
            bool processAlive = session.Process is { HasExited: false };
            bool withinSequentialWindow = processAlive
                && session.StartSegment >= 0
                && segIndex >= session.StartSegment
                && segIndex <= Math.Max(session.StartSegment + 4, highestReady + 5);

            if (!withinSequentialWindow) {
                session.KillProcess();
                CleanupSessionSegments(sessionDir);
                EnforceTotalCacheBudget();

                int threads = Math.Clamp(Math.Max(2, Environment.ProcessorCount / 2), 1, 8);
                string[] args = BuildHlsFfmpegArguments(
                    videoPath, segIndex, isRemux: false, deinterlace: deinterlace,
                    copyAudio: copyAudio, useMp4ToAnnexB: false, threadCount: threads);
                var psi = new ProcessStartInfo {
                    FileName = ffmpegPath,
                    WorkingDirectory = sessionDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = true,
                };
                foreach (string a in args) psi.ArgumentList.Add(a);

                Process? started = Process.Start(psi);
                if (started is null) return null;
                try { started.StandardInput.Close(); } catch { }
                _ = started.StandardError.ReadToEndAsync(CancellationToken.None);
                session.Process = started;
                session.StartSegment = segIndex;
            }
            watchedProcess = session.Process;
        } finally {
            session.Gate.Release();
        }

        long deadline = Environment.TickCount64 + 25_000;
        while (Environment.TickCount64 < deadline) {
            token.ThrowIfCancellationRequested();
            if (IsSegmentCompleted(sessionDir, segIndex, watchedProcess)) {
                session.LastAccessUtc = DateTimeOffset.UtcNow;
                return targetPath;
            }
            if (watchedProcess is null || watchedProcess.HasExited) {
                if (IsSegmentCompleted(sessionDir, segIndex, watchedProcess)) return targetPath;
                break;
            }
            await Task.Delay(40, token);
        }
        return IsSegmentCompleted(sessionDir, segIndex, watchedProcess) ? targetPath : null;
    }

    private static bool IsSegmentCompleted(string sessionDir, int segIndex, Process? proc)
    {
        try {
            string targetPath = Path.Combine(sessionDir, $"seg-{segIndex}.ts");
            if (!File.Exists(targetPath)) return false;
            string playlistPath = Path.Combine(sessionDir, "live.m3u8");
            if (IsSegmentListedInPlaylist(playlistPath, segIndex)) return true;
            if (proc is { HasExited: true }) {
                var info = new FileInfo(targetPath);
                return info.Exists && info.Length > 0;
            }
            return false;
        } catch {
            return false;
        }
    }

    private static bool IsSegmentListedInPlaylist(string playlistPath, int segIndex)
    {
        try {
            if (!File.Exists(playlistPath)) return false;
            using var fs = new FileStream(playlistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string expected = $"seg-{segIndex}.ts";
            string? line;
            while ((line = reader.ReadLine()) is not null) {
                if (string.Equals(line.Trim(), expected, StringComparison.Ordinal))
                    return true;
            }
            return false;
        } catch {
            return false;
        }
    }

    private static int GetHighestReadySegment(string dir)
    {
        int max = -1;
        try {
            string playlistPath = Path.Combine(dir, "live.m3u8");
            if (!File.Exists(playlistPath)) return -1;
            using var fs = new FileStream(playlistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null) {
                string trimmed = line.Trim();
                if (RemuxSegmentLineRegex().IsMatch(trimmed)) {
                    string name = Path.GetFileNameWithoutExtension(trimmed);
                    if (name.Length > 4 && int.TryParse(name.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)) {
                        if (idx > max) max = idx;
                    }
                }
            }
        } catch { }
        return max;
    }

    private static void CleanupSessionSegments(string dir)
    {
        try {
            if (!Directory.Exists(dir)) return;
            foreach (string file in Directory.EnumerateFiles(dir)) {
                try { File.Delete(file); } catch { }
            }
        } catch { }
    }

    private static void CleanupDirectorySafe(string dir)
    {
        try {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        } catch { }
    }

    private void EnforceTotalCacheBudget()
    {
        try {
            if (!Directory.Exists(cacheRoot)) return;
            var allFiles = new DirectoryInfo(cacheRoot).EnumerateFiles("seg-*.ts", SearchOption.AllDirectories)
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();
            long total = allFiles.Sum(f => f.Length);
            int idx = 0;
            while (total > MaxHlsCacheBytes && idx < allFiles.Count) {
                total -= allFiles[idx].Length;
                try { allFiles[idx].Delete(); } catch { }
                idx++;
            }
        } catch { }
    }

    private void SweepIdleSessions()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - SessionIdleTimeout;
        foreach (var pair in sessions) {
            if (pair.Value.LastAccessUtc < cutoff) {
                if (sessions.TryRemove(pair.Key, out HlsTranscodeSession? removed)) {
                    removed.Dispose();
                    CleanupDirectorySafe(removed.DirectoryPath);
                }
            }
        }
    }

    private async Task<string?> ResolveFfmpegExecutableAsync(CancellationToken token)
    {
        string? configured = null;
        try {
            configured = (await pluginSettings.ReadAsync(token)).ExecutablePath;
        } catch (OperationCanceledException) {
            throw;
        } catch { }
        FfmpegLookupResult result = locator.Locate(configured);
        return result.Found ? result.Path : null;
    }

    private async Task<ProbeStreamDetails?> RunFfprobeAsync(string videoPath, CancellationToken token)
    {
        string? configured = null;
        try {
            configured = (await pluginSettings.ReadAsync(token)).ExecutablePath;
        } catch (OperationCanceledException) {
            throw;
        } catch { }

        string? ffprobePath = locator.LocateProbe(configured);
        if (string.IsNullOrWhiteSpace(ffprobePath)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        var psi = new ProcessStartInfo {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration:stream=codec_type,codec_name,pix_fmt,field_order");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add(videoPath);

        using Process? process = Process.Start(psi);
        if (process is null) return null;
        try {
            string stdout = await process.StandardOutput.ReadToEndAsync(cts.Token);
            _ = await process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return null;

            using JsonDocument doc = JsonDocument.Parse(stdout);
            double duration = 0;
            if (doc.RootElement.TryGetProperty("format", out JsonElement fmt)
                && fmt.TryGetProperty("duration", out JsonElement durEl)
                && double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDur)) {
                duration = parsedDur;
            }
            string? vCodec = null, pixFmt = null, fieldOrder = null, aCodec = null;
            if (doc.RootElement.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array) {
                foreach (JsonElement s in streams.EnumerateArray()) {
                    string? type = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    if (type == "video" && vCodec is null) {
                        vCodec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
                        pixFmt = s.TryGetProperty("pix_fmt", out var pf) ? pf.GetString() : null;
                        fieldOrder = s.TryGetProperty("field_order", out var fo) ? fo.GetString() : null;
                    } else if (type == "audio" && aCodec is null) {
                        aCodec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
                    }
                }
            }
            return new ProbeStreamDetails(duration, vCodec, pixFmt, fieldOrder, aCodec);
        } catch {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    public void Dispose()
    {
        cleanupTimer.Dispose();
        foreach (var pair in sessions) {
            if (sessions.TryRemove(pair.Key, out HlsTranscodeSession? s)) {
                s.Dispose();
            }
        }
        CleanupDirectorySafe(cacheRoot);
    }
}
