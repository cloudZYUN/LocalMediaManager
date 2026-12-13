using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record MediaProbeResult(long MediaFileId, int DurationSeconds, int Width, int Height,
    string VideoCodec, string AudioCodec, string Message);

public sealed class MediaProbeService(
    string databasePath,
    FfmpegLocator ffmpegLocator,
    FfmpegPluginSettingsService ffmpegSettings,
    RemoteMediaStreamService streams)
{
    public async Task<MediaProbeResult> ProbeAsync(long mediaFileId, CancellationToken token = default)
    {
        ServerSideFfmpegInput ffmpegInput = await streams.ResolveServerSideFfmpegInputAsync(mediaFileId, token);
        if (!ffmpegInput.IsRemoteCloud && !File.Exists(ffmpegInput.InputPathOrUrl))
            throw new FileNotFoundException("影片文件不存在。");

        FfmpegPluginSettingsDto settings = await ffmpegSettings.ReadAsync(token);
        string? ffprobe = ffmpegLocator.LocateProbe(settings.ExecutablePath);
        if (string.IsNullOrWhiteSpace(ffprobe)) throw new InvalidOperationException("未检测到 ffprobe，无法探测媒体信息。");

        var start = new ProcessStartInfo(ffprobe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("-v"); start.ArgumentList.Add("error");
        start.ArgumentList.Add("-print_format"); start.ArgumentList.Add("json");
        start.ArgumentList.Add("-show_format"); start.ArgumentList.Add("-show_streams");
        if (!string.IsNullOrWhiteSpace(ffmpegInput.HttpProxyUrl)) {
            // Pass proxy via child process environment rather than command-line argv so credentials
            // are not exposed in process listings or ffprobe diagnostics.
            start.Environment["http_proxy"] = ffmpegInput.HttpProxyUrl;
            start.Environment["https_proxy"] = ffmpegInput.HttpProxyUrl;
            start.Environment["HTTP_PROXY"] = ffmpegInput.HttpProxyUrl;
            start.Environment["HTTPS_PROXY"] = ffmpegInput.HttpProxyUrl;
        }
        if (ffmpegInput.Headers.Count > 0) {
            string[] sanitizedHeaders = ffmpegInput.Headers
                .Select(pair => (Key: SanitizeHeaderPart(pair.Key), Value: SanitizeHeaderPart(pair.Value)))
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => $"{pair.Key}: {pair.Value}")
                .ToArray();
            if (sanitizedHeaders.Length > 0) {
                start.ArgumentList.Add("-headers");
                start.ArgumentList.Add(string.Join("\r\n", sanitizedHeaders) + "\r\n");
            }
        }
        start.ArgumentList.Add(ffmpegInput.InputPathOrUrl);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 ffprobe。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try {
            await process.WaitForExitAsync(timeout.Token);
        } catch (OperationCanceledException) {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException(token.IsCancellationRequested
                ? "媒体信息探测已取消。"
                : "媒体信息探测超时（30 秒），已终止远程 ffprobe。", token.IsCancellationRequested ? new OperationCanceledException(token) : null);
        }
        if (process.ExitCode != 0) throw new InvalidOperationException($"ffprobe 探测失败：{SanitizeError(await error)}");

        MediaProbeResult parsed = ParseProbeJson(mediaFileId, await output);
        await SaveAsync(mediaFileId, parsed, token);
        return parsed;
    }

    internal static MediaProbeResult ParseProbeJson(long mediaFileId, string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        double duration = 0;
        if (root.TryGetProperty("format", out JsonElement format)
            && format.TryGetProperty("duration", out JsonElement durationElement)
            && double.TryParse(durationElement.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double seconds))
            duration = seconds;
        int width = 0, height = 0;
        string videoCodec = "", audioCodec = "";
        if (root.TryGetProperty("streams", out JsonElement streamsElement) && streamsElement.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement stream in streamsElement.EnumerateArray()) {
                string type = stream.TryGetProperty("codec_type", out JsonElement codecType) ? codecType.GetString() ?? "" : "";
                string codec = stream.TryGetProperty("codec_name", out JsonElement codecName) ? codecName.GetString() ?? "" : "";
                if (type == "video" && width == 0) {
                    width = stream.TryGetProperty("width", out JsonElement w) && w.TryGetInt32(out int widthValue) ? widthValue : 0;
                    height = stream.TryGetProperty("height", out JsonElement h) && h.TryGetInt32(out int heightValue) ? heightValue : 0;
                    videoCodec = codec;
                } else if (type == "audio" && audioCodec.Length == 0) {
                    audioCodec = codec;
                }
            }
        }
        return new(mediaFileId, (int)Math.Round(Math.Max(0, duration)), width, height, videoCodec, audioCodec, "媒体信息探测完成。");
    }

    private async Task SaveAsync(long mediaFileId, MediaProbeResult result, CancellationToken token)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync(token);
        await using (var pragma = connection.CreateCommand()) {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(token);
        }
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE MediaFiles
               SET DurationSeconds=$duration,ResolutionWidth=$width,ResolutionHeight=$height,
                   VideoCodec=$video,AudioCodec=$audio,UpdatedAt=$at
             WHERE Id=$id
            """;
        command.Parameters.AddWithValueSafe("$duration", Math.Max(0, result.DurationSeconds));
        command.Parameters.AddWithValueSafe("$width", result.Width > 0 ? result.Width : DBNull.Value);
        command.Parameters.AddWithValueSafe("$height", result.Height > 0 ? result.Height : DBNull.Value);
        command.Parameters.AddWithValueSafe("$video", string.IsNullOrWhiteSpace(result.VideoCodec) ? DBNull.Value : result.VideoCodec);
        command.Parameters.AddWithValueSafe("$audio", string.IsNullOrWhiteSpace(result.AudioCodec) ? DBNull.Value : result.AudioCodec);
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValueSafe("$id", mediaFileId);
        await command.ExecuteNonQueryAsync(token);
    }

    private static string SanitizeHeaderPart(string? value) =>
        (value ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Trim();

    private static string SanitizeError(string value)
    {
        string redacted = RemoteConnectionService.RedactSignedUrls(value ?? "");
        redacted = System.Text.RegularExpressions.Regex.Replace(
            redacted,
            @"(https?://)([^:@/\s]+):([^@/\s]+)@",
            "$1***:***@",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        redacted = System.Text.RegularExpressions.Regex.Replace(
            redacted,
            @"(?i)(authorization|cookie|token|password|secret)\s*[:=]\s*[^\r\n;]+",
            "$1: ***");
        return Truncate(redacted);
    }

    private static string Truncate(string value) => value.Length <= 300 ? value.Trim() : value[..300].Trim();
}
