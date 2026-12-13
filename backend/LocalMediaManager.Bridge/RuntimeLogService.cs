using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace LocalMediaManager.Bridge;

public sealed record RuntimeLogStatusDto(
    string Mode,
    string? VerboseExpiresAt,
    long NormalBytes,
    long VerboseBytes,
    long TotalBytes,
    int RecentErrorCount,
    string LogDirectory,
    IReadOnlyList<string> RecentErrors);

public sealed record RuntimeLogModeCommand(string Mode);

public sealed record FrontendErrorEntryDto(
    string Timestamp,
    string Type,
    string Message,
    string? Route = null,
    string? Viewport = null,
    string? Url = null,
    int? Status = null);

public sealed record DesktopLogSnapshotDto(
    string? DesktopLog = null,
    string? DockerScrapersReport = null,
    string? RuntimeMode = null);

public sealed record RuntimeLogExportCommand(
    bool HideMediaFileNames = true,
    IReadOnlyList<FrontendErrorEntryDto>? FrontendErrors = null,
    DesktopLogSnapshotDto? DesktopSnapshot = null);

public sealed record RuntimeLogExportResult(string Path, string FileName, long Bytes);

public sealed record RuntimeLogCleanupResultDto(int DeletedFiles, int DeletedDiagnosticSessions, long FreedBytes, string LogDirectory);

/// <summary>
/// Process-wide lightweight sink for always-on normal runtime logs (<= 15 MB rolling)
/// and dedicated cloud-remote logs (<= 5 MB rolling), with strict secret redaction.
/// </summary>
public static class RuntimeLogHub
{
    private static volatile RuntimeLogService? current;

    internal static void Attach(RuntimeLogService service) => current = service;

    public static void WriteApp(string level, string category, string message) =>
        current?.AppendAppLog(level, category, message);

    public static void WriteCloud(string level, string category, string message) =>
        current?.AppendCloudLog(level, category, message);
}

/// <summary>
/// Captures Warning/Error/Critical framework & application logs plus key business Info milestones
/// into RuntimeLogService's always-on bridge-app.log.
/// </summary>
public sealed class RuntimeLogLoggerProvider(RuntimeLogService service) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new RuntimeCategoryLogger(service, categoryName);

    public void Dispose() { }

    private sealed class RuntimeCategoryLogger(RuntimeLogService service, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
        {
            if (logLevel >= LogLevel.Warning) return true;
            if (logLevel == LogLevel.Information && category.StartsWith("LocalMediaManager", StringComparison.OrdinalIgnoreCase))
                return true;
            return service.IsVerbose && logLevel >= LogLevel.Information;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            string message = formatter(state, exception);
            if (exception is not null) {
                message = string.IsNullOrWhiteSpace(message)
                    ? $"{exception.GetType().Name}: {exception.Message}"
                    : $"{message} | {exception.GetType().Name}: {exception.Message}";
            }
            string level = logLevel switch {
                LogLevel.Critical => "CRIT",
                LogLevel.Error => "ERROR",
                LogLevel.Warning => "WARN",
                LogLevel.Information => "INFO",
                _ => "DEBUG",
            };
            service.AppendAppLog(level, category, message);
        }
    }
}

public sealed class RuntimeLogService
{
    private const long AppMaxFileBytes = 5L * 1024 * 1024;    // 5 MB * 3 files = <= 15 MB normal rolling cap
    private const int AppMaxBackups = 2;
    private const long CloudMaxFileBytes = 2560L * 1024;      // 2.5 MB * 2 files = <= 5 MB rolling cap
    private const int CloudMaxBackups = 1;
    private const int RecentErrorRingCapacity = 10;
    private static readonly TimeSpan VerboseAutoRevertAfter = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Regex SecretKeyValueRegex = new(
        @"(?i)\b(authorization\s*:\s*bearer\s+|x-lmm-session\s*[:=]\s*|x-lmm-access-token\s*[:=]\s*|javinizer_session\s*=\s*|lmm_access_unlock\s*=\s*|cookie\s*[:=]\s*|api[_-]?key\s*[:=]\s*|password\s*[:=]\s*|passwd\s*[:=]\s*|secret\s*[:=]\s*|token\s*[:=]\s*)([^\s&;""'\r\n]+)",
        RegexOptions.Compiled);
    private static readonly Regex ProxyCredRegex = new(
        @"(https?://)([^:@/\s]+):([^@/\s]+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SignedQueryRegex = new(
        @"([?&](?:token|sign|signature|auth|key|raw_url|access_token|ticket|password|secret|api_key)=)[^&\s""'\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MediaPathRegex = new(
        @"(?i)(?:[a-z]:\\(?:[^\\/:*?""<>|\r\n]+\\)*[^\\/:*?""<>|\r\n]*\.(?:mp4|mkv|avi|mov|wmv|flv|ts|m2ts|webm|m4v|iso|srt|ass|ssa|vtt|nfo|jpg|jpeg|png|webp|gif)|(?:/media-roots/|/media/|/vol\d+/)[^\s""'\r\n]+)",
        RegexOptions.Compiled);

    private readonly object gate = new();
    private readonly string dataRoot;
    private readonly string databasePath;
    private readonly string runtimeLogDir;
    private readonly string exportTempDir;
    private readonly string appLogPath;
    private readonly string cloudLogPath;
    private readonly string? fnosHostDataPath;
    private readonly bool standardDockerMode;
    private readonly PerformanceDiagnosticsService perfDiagnostics;
    private readonly FnosScraperDeployService? fnosScraper;
    private readonly Queue<string> recentErrors = new();
    private volatile bool verboseEnabled;
    private DateTimeOffset? verboseExpiresAt;

    public RuntimeLogService(
        string dataRoot,
        string databasePath,
        PerformanceDiagnosticsService perfDiagnostics,
        FnosScraperDeployService? fnosScraper = null,
        string? fnosHostDataPath = null,
        bool standardDockerMode = false)
    {
        this.dataRoot = dataRoot;
        this.databasePath = databasePath;
        this.perfDiagnostics = perfDiagnostics;
        this.fnosScraper = fnosScraper;
        this.fnosHostDataPath = fnosHostDataPath;
        this.standardDockerMode = standardDockerMode;

        runtimeLogDir = Path.Combine(dataRoot, "logs", "runtime");
        exportTempDir = Path.Combine(dataRoot, "logs", "exports");
        appLogPath = Path.Combine(runtimeLogDir, "bridge-app.log");
        cloudLogPath = Path.Combine(runtimeLogDir, "cloud-remote.log");
        Directory.CreateDirectory(runtimeLogDir);
        Directory.CreateDirectory(exportTempDir);

        RuntimeLogHub.Attach(this);
        AppendAppLog("INFO", "Startup", $"Local Media Manager Server v{ProductVersion.Current} ({ResolveRuntimeMode(null)}) 启动，日志档位=normal");
    }

    public string LogDirectory => runtimeLogDir;

    public bool IsVerbose
    {
        get {
            CheckVerboseExpiry();
            return verboseEnabled;
        }
    }

    public RuntimeLogStatusDto Status()
    {
        CheckVerboseExpiry();
        lock (gate) {
            long normalBytes = SumFileSize(runtimeLogDir, "bridge-app*.log")
                + SumFileSize(runtimeLogDir, "cloud-remote*.log")
                + SumFileSize(runtimeLogDir, "bridge*.log")
                + SumFileSize(runtimeLogDir, "desktop*.log");
            long verboseBytes = perfDiagnostics.Status().LogBytes;
            return new(
                Mode: verboseEnabled ? "verbose" : "normal",
                VerboseExpiresAt: verboseEnabled ? verboseExpiresAt?.ToString("O") : null,
                NormalBytes: normalBytes,
                VerboseBytes: verboseBytes,
                TotalBytes: normalBytes + verboseBytes,
                RecentErrorCount: recentErrors.Count,
                LogDirectory: runtimeLogDir,
                RecentErrors: recentErrors.ToArray());
        }
    }

    public async Task<RuntimeLogStatusDto> SetModeAsync(string mode, CancellationToken token = default)
    {
        bool wantVerbose = string.Equals(mode?.Trim(), "verbose", StringComparison.OrdinalIgnoreCase);
        if (wantVerbose) {
            DateTimeOffset expires = DateTimeOffset.UtcNow.Add(VerboseAutoRevertAfter);
            lock (gate) {
                verboseEnabled = true;
                verboseExpiresAt = expires;
            }
            if (!perfDiagnostics.Enabled) {
                await perfDiagnostics.StartAsync(new PerformanceSessionStartCommand("runtime-log-verbose", ProductVersion.Current, null, null), token);
            }
            AppendAppLog("INFO", "RuntimeLog", $"日志档位已切换为「详细档」，将于 {expires:yyyy-MM-dd HH:mm:ss} UTC 或重启后自动切回「普通档」。");
        } else {
            lock (gate) {
                verboseEnabled = false;
                verboseExpiresAt = null;
            }
            if (perfDiagnostics.Enabled) {
                perfDiagnostics.Stop();
            }
            AppendAppLog("INFO", "RuntimeLog", "日志档位已切换为「普通档」。");
        }
        return Status();
    }

    public void AppendAppLog(string level, string category, string message)
    {
        string clean = RedactText(message, hideMediaFileNames: false).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;
        string line = $"[{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {clean}";
        lock (gate) {
            WriteRollingLineUnsafe(appLogPath, line, AppMaxFileBytes, AppMaxBackups);
            if (level is "ERROR" or "CRIT" or "WARN") {
                if (recentErrors.Count >= RecentErrorRingCapacity) recentErrors.Dequeue();
                recentErrors.Enqueue(line);
            }
        }
    }

    public void AppendCloudLog(string level, string category, string message)
    {
        string clean = RedactText(message, hideMediaFileNames: false).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;
        string line = $"[{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {clean}";
        lock (gate) {
            WriteRollingLineUnsafe(cloudLogPath, line, CloudMaxFileBytes, CloudMaxBackups);
            WriteRollingLineUnsafe(appLogPath, line, AppMaxFileBytes, AppMaxBackups);
            if (level is "ERROR" or "CRIT" or "WARN") {
                if (recentErrors.Count >= RecentErrorRingCapacity) recentErrors.Dequeue();
                recentErrors.Enqueue(line);
            }
        }
    }

    public async Task<RuntimeLogExportResult> CreateExportAsync(RuntimeLogExportCommand command, CancellationToken token = default)
    {
        CheckVerboseExpiry();
        bool hideNames = command.HideMediaFileNames;
        PruneOldExportZips();

        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        string fileName = $"lmm-logs-{stamp}.zip";
        string outputPath = Path.Combine(exportTempDir, fileName);
        if (File.Exists(outputPath)) File.Delete(outputPath);

        string summaryText = await BuildSummaryTextAsync(command, hideNames, token);
        string recentTasksJson = await BuildRecentTasksJsonAsync(hideNames, token);
        string dockerScrapersText = await BuildDockerScrapersTextAsync(command.DesktopSnapshot, hideNames, token);
        string frontendErrorsJson = BuildFrontendErrorsJson(command.FrontendErrors, hideNames);

        using (ZipArchive archive = ZipFile.Open(outputPath, ZipArchiveMode.Create)) {
            WriteTextEntry(archive, "00-summary.txt", summaryText);
            WriteTextEntry(archive, "bridge-app.log", ReadCombinedRollingLogs("bridge-app", "bridge", hideNames));
            WriteTextEntry(archive, "desktop.log", BuildDesktopLogText(command.DesktopSnapshot, hideNames));
            WriteTextEntry(archive, "docker-scrapers.txt", dockerScrapersText);
            WriteTextEntry(archive, "cloud-remote.log", ReadCombinedRollingLogs("cloud-remote", null, hideNames));
            WriteTextEntry(archive, "recent-tasks.json", recentTasksJson);
            WriteTextEntry(archive, "frontend-errors.json", frontendErrorsJson);

            // 8. detail-trace/ (included when verbose mode or recent performance session exists)
            AddDetailTraceEntries(archive, hideNames);
        }

        return new(outputPath, fileName, new FileInfo(outputPath).Length);
    }

    public RuntimeLogCleanupResultDto CleanupOldLogs()
    {
        int deletedFiles = 0;
        long freedBytes = 0;
        lock (gate) {
            foreach (string pattern in new[] { "bridge-app.*.log", "cloud-remote.*.log", "bridge.*.log", "desktop.*.log" }) {
                foreach (string file in SafeEnumerateFiles(runtimeLogDir, pattern)) {
                    try {
                        freedBytes += new FileInfo(file).Length;
                        File.Delete(file);
                        deletedFiles++;
                    } catch { /* ignore locked file */ }
                }
            }
            foreach (string activeFile in new[] { appLogPath, cloudLogPath }) {
                try {
                    if (File.Exists(activeFile)) {
                        long len = new FileInfo(activeFile).Length;
                        if (len > 0) {
                            freedBytes += len;
                            deletedFiles++;
                        }
                        using var fs = new FileStream(activeFile, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
                    }
                } catch { /* ignore locked file */ }
            }
            foreach (string zip in SafeEnumerateFiles(exportTempDir, "*.zip")) {
                try {
                    freedBytes += new FileInfo(zip).Length;
                    File.Delete(zip);
                    deletedFiles++;
                } catch { }
            }
            recentErrors.Clear();
        }
        long perfBefore = perfDiagnostics.Status().LogBytes;
        int deletedSessions = perfDiagnostics.ClearOldSessions();
        long perfAfter = perfDiagnostics.Status().LogBytes;
        freedBytes += Math.Max(0, perfBefore - perfAfter);
        return new(deletedFiles, deletedSessions, freedBytes, runtimeLogDir);
    }

    /// <summary>
    /// Non-destructive scheduled cleanup: removes expired export archives (>24h)
    /// and old rotated log files (>retentionDays) without truncating active logs.
    /// </summary>
    public RuntimeLogCleanupResultDto CleanupExpiredArtifacts(int retentionDays = 30, int exportRetentionHours = 24)
    {
        int deletedFiles = 0;
        long freedBytes = 0;
        DateTimeOffset rotatedCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(retentionDays, 1, 365));
        DateTimeOffset exportCutoff = DateTimeOffset.UtcNow.AddHours(-Math.Clamp(exportRetentionHours, 1, 168));
        lock (gate) {
            foreach (string pattern in new[] { "bridge-app.*.log", "cloud-remote.*.log", "bridge.*.log", "desktop.*.log" }) {
                foreach (string file in SafeEnumerateFiles(runtimeLogDir, pattern)) {
                    try {
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc <= rotatedCutoff.UtcDateTime) {
                            freedBytes += info.Length;
                            info.Delete();
                            deletedFiles++;
                        }
                    } catch { }
                }
            }
            foreach (string zip in SafeEnumerateFiles(exportTempDir, "*.zip")) {
                try {
                    var info = new FileInfo(zip);
                    if (info.LastWriteTimeUtc <= exportCutoff.UtcDateTime) {
                        freedBytes += info.Length;
                        info.Delete();
                        deletedFiles++;
                    }
                } catch { }
            }
        }
        return new(deletedFiles, 0, freedBytes, runtimeLogDir);
    }

    public static string RedactText(string? input, bool hideMediaFileNames)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string result = SecretKeyValueRegex.Replace(input, "$1<redacted>");
        result = ProxyCredRegex.Replace(result, "$1***:***@");
        result = SignedQueryRegex.Replace(result, "$1<redacted>");
        if (hideMediaFileNames) {
            result = MediaPathRegex.Replace(result, "<media-path-hidden>");
        }
        return result;
    }

    private void CheckVerboseExpiry()
    {
        bool expired = false;
        lock (gate) {
            if (verboseEnabled && verboseExpiresAt.HasValue && DateTimeOffset.UtcNow >= verboseExpiresAt.Value) {
                verboseEnabled = false;
                verboseExpiresAt = null;
                expired = true;
            }
        }
        if (expired) {
            if (perfDiagnostics.Enabled) perfDiagnostics.Stop();
            AppendAppLog("INFO", "RuntimeLog", "详细档已满 24 小时，已自动切回「普通档」。");
        }
    }

    private async Task<string> BuildSummaryTextAsync(RuntimeLogExportCommand command, bool hideNames, CancellationToken token)
    {
        var sb = new StringBuilder();
        RuntimeLogStatusDto status = Status();
        sb.AppendLine("=== Local Media Manager 运行日志摘要 (00-summary.txt) ===");
        sb.AppendLine($"导出时间 (UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"软件版本: v{ProductVersion.Current} (rev={Environment.GetEnvironmentVariable("LMM_SOURCE_REVISION") ?? "unknown"})");
        sb.AppendLine($"运行模式: {ResolveRuntimeMode(command.DesktopSnapshot)}");
        sb.AppendLine($"操作系统: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"当前日志档位: {(status.Mode == "verbose" ? "详细档 (verbose)" : "普通档 (normal)")}");
        if (!string.IsNullOrWhiteSpace(status.VerboseExpiresAt))
            sb.AppendLine($"详细档自动回退时间: {status.VerboseExpiresAt}");
        sb.AppendLine($"隐藏媒体文件名: {(hideNames ? "是" : "否")}");

        try {
            string rootPath = Path.GetPathRoot(Path.GetFullPath(dataRoot)) ?? dataRoot;
            var drive = new DriveInfo(rootPath);
            if (drive.IsReady) {
                sb.AppendLine($"数据盘可用空间: {drive.AvailableFreeSpace / (1024d * 1024d * 1024d):F2} GiB / {drive.TotalSize / (1024d * 1024d * 1024d):F2} GiB");
            }
        } catch { }

        if (File.Exists(databasePath)) {
            sb.AppendLine($"数据库状态: 存在 ({new FileInfo(databasePath).Length / (1024d * 1024d):F2} MiB)");
            try {
                await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
                await db.OpenAsync(token);
                await using (var pragma = db.CreateCommand()) {
                    pragma.CommandText = "PRAGMA busy_timeout = 3000;";
                    await pragma.ExecuteNonQueryAsync(token);
                }
                sb.AppendLine($"Schema 版本: {await ScalarStringAsync(db, "SELECT Value FROM DatabaseMetadata WHERE Key='SchemaVersion'", token) ?? "unknown"}");
                sb.AppendLine($"媒体库数 / 影片数 / 失败任务数: {await ScalarLongAsync(db, "SELECT COUNT(*) FROM Libraries", token)} / {await ScalarLongAsync(db, "SELECT COUNT(*) FROM Movies", token)} / {await ScalarLongAsync(db, "SELECT COUNT(*) FROM Tasks WHERE Status IN ('Failed','CompletedWithErrors','Blocked')", token)}");

                sb.AppendLine();
                sb.AppendLine("--- 媒体库概况 ---");
                await using (var libCmd = db.CreateCommand()) {
                    bool hasIsFolder = await SqlitePriority.ColumnExistsAsync(db, "Libraries", "IsFolder", token);
                    string isFolderExpr = hasIsFolder ? "COALESCE(IsFolder, 0)" : "0";
                    libCmd.CommandText = $"SELECT Id, Name, LibraryType, {isFolderExpr}, COALESCE(StorageType,'local'), IsEnabled, COALESCE(NetworkPolicy,'direct'), COALESCE(ScanSchedule,'manual') FROM Libraries ORDER BY Id";
                    await using var reader = await libCmd.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token)) {
                        string libName = hideNames ? $"Library#{reader.GetInt64(0)}" : reader.GetString(1);
                        string libType = reader.GetInt64(3) == 1 ? "Folder" : reader.GetString(2);
                        sb.AppendLine($"  - [{reader.GetInt64(0)}] {libName} | type={libType} | storage={reader.GetString(4)} | enabled={reader.GetInt64(5) == 1} | net={reader.GetString(6)} | schedule={reader.GetString(7)}");
                    }
                }

                sb.AppendLine();
                sb.AppendLine("--- 插件与代理开关（已脱敏） ---");
                string[] safeSettingKeys = [
                    "metadata.network.proxyMode",
                    "metadata.amane.enabled",
                    "metadata.metatube.enabled",
                    "metadata.javinizer.enabled",
                    "metadata.javbus.enabled",
                    "ai.provider.enabled",
                    "mediaStorage.layoutMode",
                ];
                foreach (string key in safeSettingKeys) {
                    string? val = await ScalarStringAsync(db, $"SELECT ValueJson FROM AppSettings WHERE Key='{key}'", token);
                    if (val is not null) sb.AppendLine($"  - {key} = {RedactText(val, hideNames)}");
                }
            } catch (Exception ex) {
                sb.AppendLine($"读取数据库摘要失败: {ex.GetType().Name}: {RedactText(ex.Message, hideNames)}");
            }
        } else {
            sb.AppendLine("数据库状态: 文件不存在");
        }

        sb.AppendLine();
        sb.AppendLine("--- 最近 10 条核心报错 / 警告 ---");
        if (status.RecentErrors.Count == 0) {
            sb.AppendLine("  (当前进程无近期报错/警告)");
        } else {
            foreach (string err in status.RecentErrors) {
                sb.AppendLine("  " + RedactText(err, hideNames));
            }
        }
        return sb.ToString();
    }

    private async Task<string> BuildRecentTasksJsonAsync(bool hideNames, CancellationToken token)
    {
        var items = new List<object>();
        if (File.Exists(databasePath)) {
            try {
                await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
                await db.OpenAsync(token);
                await using (var pragma = db.CreateCommand()) {
                    pragma.CommandText = "PRAGMA busy_timeout = 3000;";
                    await pragma.ExecuteNonQueryAsync(token);
                }
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT Id, TaskType, Status, Stage, Provider, TotalItems, CompletedItems,
                           ResultSummary, ErrorMessage, CreatedAt, StartedAt, CompletedAt
                      FROM Tasks
                     WHERE Status IN ('Failed','CompletedWithErrors','CompletedWithWarnings','Blocked','Cancelled')
                     ORDER BY Id DESC
                     LIMIT 30
                    """;
                var taskRows = new List<(long Id, string Type, string Status, string Stage, string Provider, long Total, long Completed, string Summary, string Error, string Created, string? Started, string? Finished)>();
                await using (var reader = await cmd.ExecuteReaderAsync(token)) {
                    while (await reader.ReadAsync(token)) {
                        taskRows.Add((
                            reader.GetInt64(0),
                            reader.IsDBNull(1) ? "" : reader.GetString(1),
                            reader.IsDBNull(2) ? "" : reader.GetString(2),
                            reader.IsDBNull(3) ? "" : reader.GetString(3),
                            reader.IsDBNull(4) ? "" : reader.GetString(4),
                            reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
                            reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
                            reader.IsDBNull(7) ? "" : reader.GetString(7),
                            reader.IsDBNull(8) ? "" : reader.GetString(8),
                            reader.IsDBNull(9) ? "" : reader.GetString(9),
                            reader.IsDBNull(10) ? null : reader.GetString(10),
                            reader.IsDBNull(11) ? null : reader.GetString(11)));
                    }
                }
                foreach (var t in taskRows) {
                    var logs = new List<object>();
                    await using var logCmd = db.CreateCommand();
                    logCmd.CommandText = "SELECT Level, Message, CreatedAt FROM TaskLogs WHERE TaskId=$id ORDER BY Id DESC LIMIT 40";
                    logCmd.Parameters.AddWithValueSafe("$id", t.Id);
                    await using var lr = await logCmd.ExecuteReaderAsync(token);
                    while (await lr.ReadAsync(token)) {
                        logs.Add(new {
                            level = lr.IsDBNull(0) ? "" : lr.GetString(0),
                            message = RedactText(lr.IsDBNull(1) ? "" : lr.GetString(1), hideNames),
                            createdAt = lr.IsDBNull(2) ? "" : lr.GetString(2),
                        });
                    }
                    logs.Reverse();
                    items.Add(new {
                        id = t.Id,
                        taskType = t.Type,
                        status = t.Status,
                        stage = t.Stage,
                        provider = t.Provider,
                        totalItems = t.Total,
                        completedItems = t.Completed,
                        resultSummary = RedactText(t.Summary, hideNames),
                        errorMessage = RedactText(t.Error, hideNames),
                        createdAt = t.Created,
                        startedAt = t.Started,
                        completedAt = t.Finished,
                        logs,
                    });
                }
            } catch (Exception ex) {
                return JsonSerializer.Serialize(new { error = RedactText(ex.Message, hideNames), items }, JsonOptions);
            }
        }
        return JsonSerializer.Serialize(new { exportedAt = DateTimeOffset.UtcNow.ToString("O"), count = items.Count, items }, JsonOptions);
    }

    private async Task<string> BuildDockerScrapersTextAsync(DesktopLogSnapshotDto? desktopSnapshot, bool hideNames, CancellationToken token)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Docker 同步服务诊断快照 (docker-scrapers.txt) ===");
        if (!string.IsNullOrWhiteSpace(desktopSnapshot?.DockerScrapersReport)) {
            sb.AppendLine("[Windows Desktop 本地 Docker 刮削栈快照]");
            sb.AppendLine(RedactText(desktopSnapshot.DockerScrapersReport, hideNames));
            sb.AppendLine();
        }

        if (fnosScraper?.IsSupported == true) {
            sb.AppendLine("[飞牛 fnOS 独立刮削项目 lmm-scraper 快照]");
            try {
                FnosScraperDeployStatusDto st = await fnosScraper.GetStatusAsync(false, token);
                sb.AppendLine($"Docker 可用: {st.DockerAvailable} ({st.DockerVersion})");
                sb.AppendLine($"状态: {st.State} / stage={st.Stage} / action={st.Action}");
                sb.AppendLine($"Amane: exists={st.AmaneExists}, running={st.AmaneRunning}, status={st.AmaneStatus}, port={st.AmanePort}, imageExists={st.AmaneImageExists}, tokenReady={st.AmaneTokenReady}");
                sb.AppendLine($"MetaTube: exists={st.MetaTubeExists}, running={st.MetaTubeRunning}, status={st.MetaTubeStatus}, port={st.MetaTubePort}, imageExists={st.MetaTubeImageExists}");
                sb.AppendLine($"Javinizer: exists={st.JavinizerExists}, running={st.JavinizerRunning}, status={st.JavinizerStatus}, port={st.JavinizerPort}, imageExists={st.JavinizerImageExists}, init={st.JavinizerInitialized}, tokenReady={st.JavinizerTokenReady}");
                if (st.MissingImages is { Count: > 0 })
                    sb.AppendLine($"缺失镜像: {string.Join("、", st.MissingImages)}");
                if (!string.IsNullOrWhiteSpace(st.JavinizerError))
                    sb.AppendLine($"Javinizer 错误: {RedactText(st.JavinizerError, hideNames)}");
                if (!string.IsNullOrWhiteSpace(st.Error))
                    sb.AppendLine($"部署错误: {RedactText(st.Error, hideNames)}");
                sb.AppendLine($"说明: {RedactText(st.Message, hideNames)}");

                foreach (string svc in new[] { "amane", "metatube", "javinizer" }) {
                    sb.AppendLine();
                    sb.AppendLine($"--- fnOS 容器最近 150 行脱敏日志 ({svc}) ---");
                    FnosScraperLogsDto logs = await fnosScraper.GetLogsAsync(svc, 150, token);
                    if (logs.Lines.Count == 0) {
                        sb.AppendLine($"  ({logs.Message})");
                    } else {
                        foreach (string line in logs.Lines.TakeLast(150)) {
                            sb.AppendLine(RedactText(line, hideNames));
                        }
                    }
                }
            } catch (Exception ex) {
                sb.AppendLine($"读取 fnOS 刮削状态失败: {ex.GetType().Name}: {RedactText(ex.Message, hideNames)}");
            }
        } else if (string.IsNullOrWhiteSpace(desktopSnapshot?.DockerScrapersReport)) {
            sb.AppendLine("当前运行环境为独立 Docker / 无本地 Docker socket 模式（按安全边界不挂载宿主 Docker socket）。");
            sb.AppendLine("如需排查独立部署的 Amane/MetaTube/Javinizer 容器，请在宿主机查看 `docker compose logs --tail 150` 或通过桌面端/飞牛端导出。");
        }
        return sb.ToString();
    }

    private string BuildDesktopLogText(DesktopLogSnapshotDto? desktopSnapshot, bool hideNames)
    {
        if (!string.IsNullOrWhiteSpace(desktopSnapshot?.DesktopLog)) {
            return RedactText(desktopSnapshot.DesktopLog, hideNames);
        }
        string localDesktopLog = ReadCombinedRollingLogs("desktop", null, hideNames);
        if (!string.IsNullOrWhiteSpace(localDesktopLog)) return localDesktopLog;
        return "(当前为浏览器 / NAS 服务端导出，未附带 Windows 桌面端 desktop.log)";
    }

    private static string BuildFrontendErrorsJson(IReadOnlyList<FrontendErrorEntryDto>? frontendErrors, bool hideNames)
    {
        var entries = (frontendErrors ?? [])
            .TakeLast(100)
            .Select(item => new {
                timestamp = item.Timestamp,
                type = item.Type,
                message = RedactText(item.Message, hideNames),
                route = item.Route,
                viewport = item.Viewport,
                url = RedactText(item.Url, hideNames),
                status = item.Status,
            })
            .ToArray();
        return JsonSerializer.Serialize(new { count = entries.Length, entries }, JsonOptions);
    }

    private void AddDetailTraceEntries(ZipArchive archive, bool hideNames)
    {
        PerformanceSessionInfo perfStatus = perfDiagnostics.Status();
        if (string.IsNullOrWhiteSpace(perfStatus.SessionId)) return;
        string sessionDir = Path.Combine(perfStatus.LogDirectory, perfStatus.SessionId);
        if (!Directory.Exists(sessionDir)) return;
        foreach (string file in SafeEnumerateFiles(sessionDir, "*")) {
            if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            try {
                string text = ReadTailText(file, 4 * 1024 * 1024);
                WriteTextEntry(archive, $"detail-trace/{Path.GetFileName(file)}", RedactText(text, hideNames));
            } catch { }
        }
    }

    private string ReadCombinedRollingLogs(string primaryPrefix, string? secondaryPrefix, bool hideNames)
    {
        var sb = new StringBuilder();
        var files = new List<string>();
        files.AddRange(SafeEnumerateFiles(runtimeLogDir, $"{primaryPrefix}.*.log").OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase));
        string mainFile = Path.Combine(runtimeLogDir, $"{primaryPrefix}.log");
        if (File.Exists(mainFile)) files.Add(mainFile);
        if (!string.IsNullOrWhiteSpace(secondaryPrefix)) {
            string secFile = Path.Combine(runtimeLogDir, $"{secondaryPrefix}.log");
            if (File.Exists(secFile)) files.Add(secFile);
        }
        foreach (string file in files) {
            try {
                string content = ReadTailText(file, 2 * 1024 * 1024);
                if (string.IsNullOrWhiteSpace(content)) continue;
                sb.AppendLine($"===== {Path.GetFileName(file)} =====");
                sb.AppendLine(RedactText(content, hideNames));
            } catch { }
        }
        return sb.Length == 0 ? $"(暂无 {primaryPrefix}.log 记录)" : sb.ToString();
    }

    private string ResolveRuntimeMode(DesktopLogSnapshotDto? desktopSnapshot)
    {
        if (!string.IsNullOrWhiteSpace(desktopSnapshot?.RuntimeMode)) return desktopSnapshot.RuntimeMode!;
        if (!string.IsNullOrWhiteSpace(fnosHostDataPath)) return "飞牛 fnOS 原生应用";
        if (standardDockerMode) return "通用 NAS / Docker";
        if (OperatingSystem.IsWindows()) return "Windows 桌面端（本机模式）";
        return "Linux Server";
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content ?? "");
    }

    private static void WriteRollingLineUnsafe(string path, string line, long maxBytes, int maxBackups)
    {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length >= maxBytes) {
                RotateFilesUnsafe(path, maxBackups);
            }
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.WriteLine(line);
        } catch { /* logging must never crash caller */ }
    }

    private static void RotateFilesUnsafe(string path, int maxBackups)
    {
        string dir = Path.GetDirectoryName(path)!;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = maxBackups; i >= 1; i--) {
            string src = i == 1 ? path : Path.Combine(dir, $"{stem}.{i - 1}{ext}");
            string dst = Path.Combine(dir, $"{stem}.{i}{ext}");
            if (File.Exists(dst)) {
                try { File.Delete(dst); } catch { }
            }
            if (File.Exists(src)) {
                try { File.Move(src, dst, true); } catch { }
            }
        }
    }

    private void PruneOldExportZips()
    {
        try {
            foreach (string file in SafeEnumerateFiles(exportTempDir, "*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(2)) {
                try { File.Delete(file); } catch { }
            }
        } catch { }
    }

    private static string ReadTailText(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes) {
            stream.Seek(-maxBytes, SeekOrigin.End);
        }
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        if (stream.Position > 0) reader.ReadLine(); // drop partial first line
        return reader.ReadToEnd();
    }

    private static long SumFileSize(string dir, string pattern)
    {
        long total = 0;
        foreach (string file in SafeEnumerateFiles(dir, pattern)) {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return [];
        try { return Directory.EnumerateFiles(dir, pattern).ToArray(); }
        catch { return []; }
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection db, string sql, CancellationToken token)
    {
        try {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(token) ?? 0);
        } catch { return 0; }
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection db, string sql, CancellationToken token)
    {
        try {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            object? val = await cmd.ExecuteScalarAsync(token);
            return val is null or DBNull ? null : Convert.ToString(val);
        } catch { return null; }
    }
}
