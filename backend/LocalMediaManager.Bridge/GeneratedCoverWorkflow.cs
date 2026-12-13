using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalMediaManager.Bridge;

public sealed record GeneratedCoverSettingsDto(bool Enabled = true, bool CheckOnStartup = true, bool BackgroundGeneration = true, string Scope = "Recent", int MaxConcurrentJobs = 3);

public sealed class GeneratedCoverSettingsService(string databasePath)
{
    private const string Key = "movieWall.generatedCover.settings";
    public async Task<GeneratedCoverSettingsDto> ReadAsync(CancellationToken token = default)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT ValueJson FROM AppSettings WHERE Key=$key";
        command.Parameters.AddWithValueSafe("$key", Key);
        string? value = (await command.ExecuteScalarAsync(token))?.ToString();
        try { return Normalize(string.IsNullOrWhiteSpace(value) ? null : JsonSerializer.Deserialize<GeneratedCoverSettingsDto>(value)); }
        catch (JsonException) { return new(); }
    }
    public async Task<GeneratedCoverSettingsDto> SaveAsync(GeneratedCoverSettingsDto value, CancellationToken token = default)
    {
        GeneratedCoverSettingsDto clean = Normalize(value);
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES($key,$value,'json',$at) ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,UpdatedAt=excluded.UpdatedAt";
        command.Parameters.AddWithValueSafe("$key", Key); command.Parameters.AddWithValueSafe("$value", JsonSerializer.Serialize(clean)); command.Parameters.AddWithValueSafe("$at", Now());
        await command.ExecuteNonQueryAsync(token); return clean;
    }
    private static GeneratedCoverSettingsDto Normalize(GeneratedCoverSettingsDto? value) => new(value?.Enabled ?? true, value?.CheckOnStartup ?? true, value?.BackgroundGeneration ?? true,
        string.Equals(value?.Scope, "All", StringComparison.OrdinalIgnoreCase) ? "All" : "Recent", Math.Clamp(value?.MaxConcurrentJobs ?? 3, 1, 4));
    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString()); await c.OpenAsync(token); await SqlitePriority.ConfigureConnectionAsync(c, mode, token); return c; }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
}

public sealed class GeneratedCoverTaskService(
    string databasePath, string imageRoot, CoverResolver covers, GeneratedCoverSettingsService settings,
    FfmpegLocator ffmpegLocator, TaskLogService logs, IFaceDetectionService faces,
    FfmpegPluginSettingsService? ffmpegSettings = null, ImageWorkflowService? images = null) : BackgroundService
{
    private const string TaskType = "GeneratedCover";
    private const int MaxConsecutiveCaptureFailures = 3;
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> cancellations = new();
    internal bool IsExecuting(long id) => cancellations.ContainsKey(id);
    internal Task SignalCancellation(long id) => cancellations.TryGetValue(id, out var source) ? source.CancelAsync() : Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 备用封面不再由后台自动入队或领取执行。同步结束时只会复用已有截图，
        // 手动历史接口保留用于兼容旧数据，但不会在服务启动后恢复旧任务。
        try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task<bool> TryBusyOperationAsync(string operation, Func<CancellationToken, Task> action,
        CancellationToken token, Action<string>? warning = null)
    {
        try {
            await SqliteBusyRetry.ExecuteAsync(action, token);
            return true;
        } catch (SqliteException error) when (SqliteBusyRetry.IsBusy(error)) {
            SqliteLockDiagnostics.ObserveException(error, operation, worker: "GeneratedCoverTaskService");
            string message = $"GeneratedCover skipped {operation} after SQLite busy/locked retries: {error.Message}";
            if (warning is null) Console.Error.WriteLine(message);
            else warning(message);
            return false;
        }
    }

    private async Task<GeneratedCoverSettingsDto?> TryReadSettingsAsync(CancellationToken token)
    {
        GeneratedCoverSettingsDto? value = null;
        if (!await TryBusyOperationAsync("读取备用封面设置", async cancellationToken =>
                value = await settings.ReadAsync(cancellationToken), token)) return null;
        return value;
    }

    private async Task RunWorkerAsync(long taskId, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellations[taskId] = linked;
        try { await RunAsync(taskId, linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception error) { await FailAsync(taskId, error.Message, CancellationToken.None); }
        finally { cancellations.TryRemove(taskId, out _); }
    }

    private async Task RequeueInterruptedTasksAsync(CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await ExecuteAsync(connection, "UPDATE Tasks SET Status='Pending',Stage='Pending',Progress=0,UpdatedAt=$at WHERE TaskType=$type AND Status IN ('Preparing','Running')", token,
            ("$type", TaskType), ("$at", Now()));
    }

    public async Task<int> EnqueueEligibleAsync(GeneratedCoverSettingsDto? configured = null, CancellationToken token = default)
    {
        GeneratedCoverSettingsDto value = configured ?? await settings.ReadAsync(token);
        if (!value.Enabled || !value.BackgroundGeneration) return 0;
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT m.Id FROM Movies m WHERE EXISTS(SELECT 1 FROM MediaFiles f WHERE f.MovieId=m.Id AND f.MediaType='Video' AND f.ExistsState<>'Missing') ORDER BY COALESCE(m.ImportedAt,m.CreatedAt) DESC,m.Id DESC LIMIT {(value.Scope == "All" ? 10000 : 100)}";
        var movies = new List<long>(); await using (SqliteDataReader reader = await command.ExecuteReaderAsync(token)) while (await reader.ReadAsync(token)) movies.Add(reader.GetInt64(0));
        int queued = 0;
        foreach (long movieId in movies) {
            token.ThrowIfCancellationRequested();
            if (await HasActiveScanImportSyncAsync(movieId, token)) continue;
            if (await covers.HasFormalPosterAsync(movieId, token) || !await NeedsGenerationAsync(connection, movieId, token)) continue;
            long active = await ScalarAsync(connection, "SELECT COUNT(*) FROM Tasks WHERE TaskType=$type AND CurrentMovieId=$movie AND Status IN ('Pending','Preparing','Running')", token, ("$type", TaskType), ("$movie", movieId));
            if (active > 0) continue;
            string at = Now(); await ExecuteAsync(connection, "INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CurrentMovieId,CreatedAt,UpdatedAt) VALUES($type,'Pending','Pending',0,1,0,$payload,$movie,$at,$at)", token,
                ("$type", TaskType), ("$payload", JsonSerializer.Serialize(new { MovieId = movieId })), ("$movie", movieId), ("$at", at)); queued++;
        }
        return queued;
    }

    public async Task<TaskMutationResult> CancelAsync(long taskId)
    {
        if (cancellations.TryGetValue(taskId, out CancellationTokenSource? cancellation)) cancellation.Cancel();
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, CancellationToken.None);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Tasks
               SET Status='Cancelled',Stage='Cancelled',CancellationRequested=1,CompletedAt=$at,UpdatedAt=$at
             WHERE Id=$id AND TaskType=$type
            """;
        command.Parameters.AddWithValueSafe("$id", taskId);
        command.Parameters.AddWithValueSafe("$type", TaskType);
        command.Parameters.AddWithValueSafe("$at", Now());
        if (await command.ExecuteNonQueryAsync() == 0) throw new KeyNotFoundException("未找到备用封面生成任务。");
        await logs.WriteAsync(taskId, "Info", "备用封面生成任务已取消。");
        return new(taskId, "Cancelled", "备用封面生成任务已取消。");
    }

    private async Task RunAsync(long taskId, CancellationToken token)
    {
        long movieId;
        await using (SqliteConnection taskConn = await OpenAsync(SqliteOpenMode.ReadOnly, token))
            movieId = await ScalarAsync(taskConn, "SELECT CurrentMovieId FROM Tasks WHERE Id=$id", token, ("$id", taskId));
        try {
            using var deletePermit = await MediaMutationGuard.EnterAsync(databasePath, movieId, [], token);
            if (movieId > 0 && await HasActiveScanImportSyncAsync(movieId, token))
            {
                await CompleteAsync(taskId, "影片正在等待元数据同步，暂不生成截图兜底封面。", token);
                return;
            }
            if (movieId <= 0 || await covers.HasFormalPosterAsync(movieId, token)) { await CompleteAsync(taskId, "已存在正式海报，跳过备用封面生成。", token); return; }
            await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
            string? video = await TextAsync(connection, "SELECT FilePath FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND ExistsState<>'Missing' ORDER BY IsPrimary DESC,Id LIMIT 1", token, ("$movie", movieId));
            if (string.IsNullOrWhiteSpace(video) || !File.Exists(video)) throw new FileNotFoundException("影片文件不存在，无法生成备用封面。", video);
            FfmpegPluginSettingsDto captureSettings = await (ffmpegSettings ?? new FfmpegPluginSettingsService(databasePath)).ReadAsync(token);
            if (!captureSettings.Enabled) { await CompleteAsync(taskId, "FFmpeg 截图工具已关闭，跳过生成。", token); return; }
            FfmpegLookupResult lookup = !string.IsNullOrWhiteSpace(captureSettings.ExecutablePath) && File.Exists(captureSettings.ExecutablePath)
                ? new(true, captureSettings.ExecutablePath, "Configured", "使用插件设置中的 FFmpeg。")
                : ffmpegLocator.Locate();
            if (!lookup.Found || string.IsNullOrWhiteSpace(lookup.Path)) throw new FileNotFoundException(lookup.Message);
            await MarkRunningAsync(taskId, token);
            await logs.WriteAsync(taskId, "Info", $"开始生成智能截图池：候选 {captureSettings.CandidateCount} 张，最多保留 {captureSettings.RetainedCount} 张。", token);
            TimeSpan duration = await ProbeDurationAsync(ffmpegLocator.LocateProbe(), video, token) ?? TimeSpan.FromMinutes(1);
            string directory = Path.Combine(imageRoot, "Cache", "GeneratedCovers", movieId.ToString(CultureInfo.InvariantCulture)); Directory.CreateDirectory(directory);
            string workDirectory = Path.Combine(directory, $".run-{Guid.NewGuid():N}"); Directory.CreateDirectory(workDirectory);
            var retained = new List<Candidate>();
            int attempts = captureSettings.CandidateCount;
            int captureFailures = 0;
            int consecutiveCaptureFailures = 0;
            string? lastCaptureError = null;
            bool faceScoringAvailable = true;
            try {
                for (int index = 1; index <= attempts; index++) {
                    double seconds = Math.Max(.1, duration.TotalSeconds * index / (attempts + 1d));
                    string candidatePath = Path.Combine(workDirectory, $"candidate-{index:D3}.jpg");
                    try {
                        await CaptureAsync(lookup.Path, video, candidatePath, seconds, token);
                        consecutiveCaptureFailures = 0;
                        ScreenshotQuality quality = ScreenshotQualityAnalyzer.Analyze(candidatePath);
                        (FaceDetectionResult detected, faceScoringAvailable) = await DetectFacesOrFallbackAsync(
                            faces, candidatePath, faceScoringAvailable,
                            (warning, cancellationToken) => logs.WriteAsync(taskId, "Warning", warning, cancellationToken), token);
                        double score = Score(quality, detected);
                        int duplicateDistance = retained.Count == 0 ? 64 : retained.Min(item => ScreenshotQualityAnalyzer.HashDistance(item.Quality.PerceptualHash, quality.PerceptualHash));
                        string? rejected = RejectReason(quality, duplicateDistance);
                        await logs.WriteAsync(taskId, "Info", $"候选 {index}/{attempts}：亮度={quality.Brightness:0.000}，清晰度={quality.Sharpness:0.000}，人脸={detected.Faces.Count}，重复距离={duplicateDistance}/64，评分={score:0.0}，结果={rejected ?? "保留候选"}。", token);
                        if (rejected is not null) { TryDelete(candidatePath); continue; }
                        retained.Add(new(index, candidatePath, seconds, quality, detected, score, duplicateDistance));
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception error) {
                        captureFailures++;
                        consecutiveCaptureFailures++;
                        lastCaptureError = error.Message;
                        TryDelete(candidatePath);
                        await logs.WriteAsync(taskId, "Warning", $"候选截图 {index}/{attempts} 生成失败，继续尝试下一候选：{error.Message}", token);
                        if (consecutiveCaptureFailures >= MaxConsecutiveCaptureFailures) throw new InvalidOperationException($"连续 {MaxConsecutiveCaptureFailures} 个候选截图生成失败，已停止本任务。最后错误：{lastCaptureError}");
                    }
                }
                if (retained.Count == 0 && captureFailures == attempts) throw new InvalidOperationException($"所有候选截图生成失败。最后错误：{lastCaptureError}");
                if (retained.Count == 0) throw new InvalidOperationException("所有候选截图均为黑屏、过暗、模糊、重复或不可用。");
                IReadOnlyList<Candidate> selected = retained.OrderByDescending(item => item.Score).Take(Math.Min(captureSettings.RetainedCount, retained.Count)).ToArray();
                ClearGeneratedOutput(directory);
                var finalized = new List<Candidate>();
                for (int rank = 0; rank < selected.Count; rank++) {
                    string target = Path.Combine(directory, $"still-{rank + 1:D2}.jpg");
                    File.Move(selected[rank].Path, target);
                    finalized.Add(selected[rank] with { Path = target });
                }
                Candidate recommended = finalized[0];
                if (images is null) throw new InvalidOperationException("智能截图池未配置图片登记服务。");
                await images.ReplaceGeneratedScreenshotsAsync(movieId, finalized.Select(item => item.Path).ToArray(), recommended.Path, token);
                FileInfo source = new(video); await SaveAsync(movieId, source, recommended.Path, recommended.Seconds, recommended.Score, token);
                await CompleteAsync(taskId, $"智能截图池完成：实际尝试 {attempts} 次，保留 {finalized.Count} 张，推荐 {Path.GetFileName(recommended.Path)}。推荐截图已作为备用封面，正式 Poster 未覆盖。", token);
            } finally {
                TryDeleteDirectory(workDirectory);
            }
        } catch (Exception error) when (error is not OperationCanceledException) { await FailAsync(taskId, error.Message, token); }
    }

    internal static double Score(ScreenshotQuality quality, FaceDetectionResult faces)
    {
        double brightness = Math.Max(0, 1 - Math.Abs(quality.Brightness - .5) / .5) * 25;
        double sharpness = Math.Clamp(quality.Sharpness / .10, 0, 1) * 30;
        FaceRectangle? face = faces.LargestFace;
        double faceScore = face is null ? 0 : Math.Clamp(face.Area / .18, 0, 1) * 25 + Math.Clamp(face.Confidence, 0, 1) * 12 + Math.Min(faces.Faces.Count - 1, 3) * 2;
        return brightness + sharpness + faceScore;
    }

    internal static async Task<(FaceDetectionResult Result, bool Available)> DetectFacesOrFallbackAsync(
        IFaceDetectionService faces, string imagePath, bool available,
        Func<string, CancellationToken, Task> writeWarning, CancellationToken token)
    {
        if (!available) return (new([], "unavailable"), false);
        try { return (await faces.DetectAsync(imagePath, token), true); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) {
            await writeWarning($"face-detection-yunet 不可用，已跳过人脸评分并继续使用基础截图评分。原因：{error.Message}", token);
            return (new([], "unavailable"), false);
        }
    }

    private async Task<bool> HasActiveScanImportSyncAsync(long movieId, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        long count = await ScalarAsync(connection, """
            SELECT COUNT(*) FROM Tasks
             WHERE TaskType='Sync' AND CurrentMovieId=$movie
               AND Status IN ('Pending','Preparing','FetchingMetadata','DownloadingImages','WritingMetadata','WritingNfo','Running')
               AND json_extract(PayloadJson,'$.Trigger')='ScanImport'
            """, token, ("$movie", movieId));
        return count > 0;
    }

    private static string? RejectReason(ScreenshotQuality quality, int duplicateDistance)
    {
        if (quality.BlackRatio >= .85) return "黑屏";
        if (quality.Brightness < .10 || quality.Brightness > .95) return "过暗或过曝";
        if (quality.Sharpness < .018) return "模糊";
        return duplicateDistance <= 5 ? "重复" : null;
    }

    private async Task<bool> NeedsGenerationAsync(SqliteConnection connection, long movieId, CancellationToken token)
    {
        string? video = await TextAsync(connection, "SELECT FilePath FROM MediaFiles WHERE MovieId=$movie AND MediaType='Video' AND ExistsState<>'Missing' ORDER BY IsPrimary DESC,Id LIMIT 1", token, ("$movie", movieId));
        if (string.IsNullOrWhiteSpace(video) || !File.Exists(video)) return false;
        FileInfo file = new(video); await using SqliteCommand command = connection.CreateCommand(); command.CommandText = "SELECT SourceVideoPath,SourceVideoSize,SourceVideoModifiedTime,GeneratedCoverPath FROM GeneratedCoverInfo WHERE MovieId=$movie"; command.Parameters.AddWithValueSafe("$movie", movieId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token); if (!await reader.ReadAsync(token)) return true;
        return !string.Equals(Path.GetFullPath(video), Path.GetFullPath(reader.GetString(0)), StringComparison.OrdinalIgnoreCase) || file.Length != reader.GetInt64(1) || file.LastWriteTimeUtc.Ticks.ToString() != reader.GetString(2) || !File.Exists(reader.GetString(3));
    }
    private async Task SaveAsync(long movieId, FileInfo video, string cover, double seconds, double score, CancellationToken token)
    {
        await using SqliteConnection connection = await OpenAsync(SqliteOpenMode.ReadWrite, token); string at = Now();
        await ExecuteAsync(connection, "INSERT INTO GeneratedCoverInfo(MovieId,SourceVideoPath,SourceVideoSize,SourceVideoModifiedTime,GeneratedCoverPath,FramePosition,Score,CreatedAt) VALUES($movie,$video,$size,$modified,$cover,$position,$score,$at) ON CONFLICT(MovieId) DO UPDATE SET SourceVideoPath=excluded.SourceVideoPath,SourceVideoSize=excluded.SourceVideoSize,SourceVideoModifiedTime=excluded.SourceVideoModifiedTime,GeneratedCoverPath=excluded.GeneratedCoverPath,FramePosition=excluded.FramePosition,Score=excluded.Score,CreatedAt=excluded.CreatedAt", token,
            ("$movie", movieId), ("$video", video.FullName), ("$size", video.Length), ("$modified", video.LastWriteTimeUtc.Ticks.ToString()), ("$cover", cover), ("$position", seconds), ("$score", score), ("$at", at));
    }
    private async Task<long?> ClaimAsync(CancellationToken token) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite, token); long id = await ScalarAsync(c, "SELECT COALESCE(MIN(Id),0) FROM Tasks WHERE TaskType=$type AND Status='Pending'", token, ("$type", TaskType)); if (id == 0) return null; await ExecuteAsync(c, "UPDATE Tasks SET Status='Preparing',Stage='Preparing',UpdatedAt=$at WHERE Id=$id AND Status='Pending'", token, ("$id", id), ("$at", Now())); return id; }
    private async Task MarkRunningAsync(long id, CancellationToken token) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite, token); await ExecuteAsync(c, "UPDATE Tasks SET Status='Running',Stage='Running',Progress=20,StartedAt=COALESCE(StartedAt,$at),UpdatedAt=$at WHERE Id=$id", token, ("$id", id), ("$at", Now())); }
    private async Task CompleteAsync(long id, string summary, CancellationToken token) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite, token); await ExecuteAsync(c, "UPDATE Tasks SET Status='Completed',Stage='Completed',Progress=100,CompletedItems=1,ResultSummary=$summary,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", token, ("$id", id), ("$summary", summary), ("$at", Now())); await logs.WriteAsync(id, "Info", summary, token); }
    private async Task FailAsync(long id, string error, CancellationToken token) { await using SqliteConnection c = await OpenAsync(SqliteOpenMode.ReadWrite, token); await ExecuteAsync(c, "UPDATE Tasks SET Status='Failed',Stage='Failed',ErrorMessage=$error,CompletedAt=$at,UpdatedAt=$at WHERE Id=$id", token, ("$id", id), ("$error", error), ("$at", Now())); await logs.WriteAsync(id, "Warning", $"备用封面生成失败：{error}", token); }
    private static async Task CaptureAsync(string ffmpeg, string video, string path, double seconds, CancellationToken token)
    {
        using Process process = new() { StartInfo = CreateCaptureStartInfo(ffmpeg, video, path, seconds) };
        process.Start();
        Task<string> errorOutputTask = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(CaptureTimeout);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) {
            if (!process.HasExited) {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            string detail = SummarizeFfmpegError(await errorOutputTask, video, path);
            if (!token.IsCancellationRequested) throw new TimeoutException($"FFmpeg 截图超过 {CaptureTimeout.TotalSeconds:0} 秒，已停止进程。{detail}");
            throw;
        }
        string errorOutput = await errorOutputTask;
        if (process.ExitCode != 0 || !File.Exists(path)) throw new InvalidOperationException($"FFmpeg 未生成有效截图。{SummarizeFfmpegError(errorOutput, video, path)}");
    }
    internal static ProcessStartInfo CreateCaptureStartInfo(string ffmpeg, string video, string path, double seconds)
    {
        var startInfo = new ProcessStartInfo { FileName = ffmpeg, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-threads", "1", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", video, "-frames:v", "1", "-q:v", "2", path }) startInfo.ArgumentList.Add(arg);
        return startInfo;
    }
    internal static string SummarizeFfmpegError(string error, string video, string output)
    {
        if (string.IsNullOrWhiteSpace(error)) return "";
        string safe = error.Replace(video, Path.GetFileName(video), StringComparison.OrdinalIgnoreCase)
            .Replace(output, Path.GetFileName(output), StringComparison.OrdinalIgnoreCase);
        safe = string.Join(' ', safe.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (safe.Length > 500) safe = safe[^500..];
        return $" FFmpeg：{safe}";
    }
    private static async Task<TimeSpan?> ProbeDurationAsync(string? probe, string video, CancellationToken token) { if (string.IsNullOrWhiteSpace(probe) || !File.Exists(probe)) return null; using Process p = new() { StartInfo = new ProcessStartInfo { FileName = probe, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true } }; foreach (string arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", video }) p.StartInfo.ArgumentList.Add(arg); p.Start(); string value = await p.StandardOutput.ReadToEndAsync(token); await p.WaitForExitAsync(token); return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null; }
    private async Task<SqliteConnection> OpenAsync(SqliteOpenMode mode, CancellationToken token) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Cache = SqliteCacheMode.Private }.ToString()); await c.OpenAsync(token); await SqlitePriority.ConfigureConnectionAsync(c, mode, token); return c; }
    private static async Task ExecuteAsync(SqliteConnection c, string sql, CancellationToken token, params (string Name, object? Value)[] values) { await using SqliteCommand command = c.CreateCommand(); command.CommandText = sql; foreach ((string n, object? v) in values) command.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); await command.ExecuteNonQueryAsync(token); }
    private static async Task<long> ScalarAsync(SqliteConnection c, string sql, CancellationToken token, params (string Name, object? Value)[] values) { await using SqliteCommand command = c.CreateCommand(); command.CommandText = sql; foreach ((string n, object? v) in values) command.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return Convert.ToInt64(await command.ExecuteScalarAsync(token) ?? 0L); }
    private static async Task<string?> TextAsync(SqliteConnection c, string sql, CancellationToken token, params (string Name, object? Value)[] values) { await using SqliteCommand command = c.CreateCommand(); command.CommandText = sql; foreach ((string n, object? v) in values) command.Parameters.AddWithValueSafe(n, v ?? DBNull.Value); return (await command.ExecuteScalarAsync(token))?.ToString(); }
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private static void ClearGeneratedOutput(string directory)
    {
        foreach (string path in Directory.EnumerateFiles(directory, "*.jpg", SearchOption.TopDirectoryOnly)) TryDelete(path);
    }
    private static void TryDeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
    }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private sealed record Candidate(int Index, string Path, double Seconds, ScreenshotQuality Quality, FaceDetectionResult Faces, double Score, int DuplicateDistance);
}
