using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record LogFileDto(string Name, string Path, long Bytes, string LastWriteTime, bool Active, bool Eligible, string Reason);
public sealed record LogCleanupPreviewDto(string LogDirectory, int RetentionDays, int FileCount, long TotalBytes, int DeletableCount,
    long DeletableBytes, string? OldestLogTime, IReadOnlyList<string> ActiveLogs, IReadOnlyList<LogFileDto> Files, string ConfirmationToken);
public sealed record LogCleanupCommand(int? RetentionDays = null, bool IncludeAllHistory = false, string? ConfirmationToken = null);
public sealed record LogCleanupResult(int DeletedFiles, long FreedBytes, int FailedFiles, IReadOnlyList<string> Failures, string Message);

public sealed record UpdateCheckResult(string CurrentVersion, string Status, string Message, string? LatestVersion,
    string? ReleaseUrl, string? ReleaseNotes, string CheckedAt,
    string? InstallerDownloadUrl = null, string? InstallerFileName = null, long? InstallerSizeBytes = null, string? InstallerSha256 = null);

public sealed record DesktopUpdateDownloadCommand(string DownloadUrl, string FileName, string ExpectedSha256, string? Version = null, long? ExpectedSizeBytes = null);

public sealed record DesktopUpdateDownloadStatus(
    string State,
    string? Version,
    string? FileName,
    string? FilePath,
    long DownloadedBytes,
    long? TotalBytes,
    double Progress,
    string? ExpectedSha256,
    string? ActualSha256,
    string? Error,
    string UpdatedAt);

public sealed class LogMaintenanceService(string? logRoot = null)
{
    private static readonly HashSet<string> ActiveNames = new(StringComparer.OrdinalIgnoreCase) { "bridge.log", "migration.log" };
    private string LogRoot => logRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalMediaManager", "logs");

    public LogCleanupPreviewDto Preview(int retentionDays, bool includeAllHistory = false)
    {
        int days = NormalizeRetentionDays(retentionDays);
        Directory.CreateDirectory(LogRoot);
        DateTime? cutoff = days == 0 ? null : DateTime.UtcNow.AddDays(-days);
        List<LogFileDto> files = EnumerateLogFiles(days, includeAllHistory, cutoff).ToList();
        List<LogFileDto> deletable = files.Where(file => file.Eligible).ToList();
        return new(LogRoot, days, files.Count, files.Sum(file => file.Bytes), deletable.Count, deletable.Sum(file => file.Bytes),
            files.Count == 0 ? null : files.Min(file => DateTime.Parse(file.LastWriteTime).ToUniversalTime()).ToString("O"),
            files.Where(file => file.Active).Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList(),
            files, ConfirmationToken(days, includeAllHistory, deletable));
    }

    public LogCleanupResult Cleanup(LogCleanupCommand command)
    {
        int days = NormalizeRetentionDays(command.RetentionDays ?? 30);
        bool includeAll = command.IncludeAllHistory;
        LogCleanupPreviewDto preview = Preview(days, includeAll);
        if (string.IsNullOrWhiteSpace(command.ConfirmationToken) || command.ConfirmationToken != preview.ConfirmationToken)
            throw new UnauthorizedAccessException("日志清理预览已过期，请重新预览。");

        int deleted = 0;
        long freed = 0;
        var failures = new List<string>();
        foreach (LogFileDto file in preview.Files.Where(file => file.Eligible))
        {
            try
            {
                long bytes = File.Exists(file.Path) ? new FileInfo(file.Path).Length : 0;
                File.Delete(file.Path);
                deleted++;
                freed += bytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{file.Name}: {error.Message}");
            }
        }

        return new(deleted, freed, failures.Count, failures, failures.Count == 0
            ? $"已删除 {deleted} 个历史日志文件。"
            : $"已删除 {deleted} 个历史日志文件，{failures.Count} 个文件删除失败。");
    }

    private IEnumerable<LogFileDto> EnumerateLogFiles(int retentionDays, bool includeAllHistory, DateTime? cutoff)
    {
        if (!Directory.Exists(LogRoot)) yield break;
        foreach (string path in Directory.EnumerateFiles(LogRoot, "*.log*", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName))
        {
            FileInfo info;
            try { info = new FileInfo(path); }
            catch { continue; }
            bool active = ActiveNames.Contains(info.Name);
            bool oldEnough = cutoff.HasValue && info.LastWriteTimeUtc < cutoff.Value;
            bool eligible = !active && (includeAllHistory || oldEnough);
            string reason = active ? "当前活动日志，保留" : eligible ? "可安全清理" : retentionDays == 0 ? "永久保留" : $"保留 {retentionDays} 天内日志";
            yield return new(info.Name, info.FullName, info.Exists ? info.Length : 0, info.LastWriteTimeUtc.ToString("O"), active, eligible, reason);
        }
    }

    private static int NormalizeRetentionDays(int days) => days is 0 or 7 or 14 or 30 or 90 ? days : 30;

    private static string ConfirmationToken(int days, bool includeAll, IReadOnlyList<LogFileDto> files)
    {
        string state = JsonSerializer.Serialize(new
        {
            days,
            includeAll,
            files = files.Select(file => new { file.Path, file.Bytes, file.LastWriteTime })
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("lmm-log-cleanup|" + state))).ToLowerInvariant();
    }
}

public sealed class UpdateCheckService(
    HttpClient http,
    string databasePath,
    MetadataProviderSettingsService? metadataSettings = null,
    Func<ProviderNetworkSettingsDto, HttpClient>? clientFactory = null)
{
    private static string CurrentVersion => ProductVersion.Current;
    private const string LatestReleaseUrl = "https://api.github.com/repos/xiaoxuan19911030-commits/LocalMediaManager/releases/latest";
    private const string ReleasesPage = "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases";

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken token = default)
    {
        string checkedAt = DateTimeOffset.UtcNow.ToString("O");
        try
        {
            ProviderNetworkSettingsDto network = ProviderNetworkSettingsDto.Default;
            if (metadataSettings is not null)
            {
                try { network = await metadataSettings.ReadNetworkAsync(); }
                catch { network = ProviderNetworkSettingsDto.Default; }
            }
            using HttpClient? scopedClient = clientFactory is not null
                ? clientFactory(network)
                : metadataSettings is not null
                    ? ProviderHttpClients.Create(20, network)
                    : null;
            HttpClient activeClient = scopedClient ?? http;

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            request.Headers.UserAgent.ParseAdd($"LocalMediaManager/{ProductVersion.Current}");
            using HttpResponseMessage response = await activeClient.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
                return await SaveResultAsync(new(CurrentVersion, "network-error", $"无法连接更新服务：HTTP {(int)response.StatusCode}", null, ReleasesPage, null, checkedAt), token);
            GitHubRelease? release = await response.Content.ReadFromJsonAsync<GitHubRelease>(cancellationToken: token);
            if (release is null || string.IsNullOrWhiteSpace(release.TagName))
                return await SaveResultAsync(new(CurrentVersion, "invalid-response", "更新信息无效。", null, ReleasesPage, null, checkedAt), token);
            string latest = release.TagName.Trim().TrimStart('v', 'V');
            int comparison = CompareVersions(CurrentVersion, latest);
            string status = comparison < 0 ? "update-available" : comparison > 0 ? "current-newer" : "up-to-date";
            string message = status switch
            {
                "update-available" => $"发现新版本 {release.TagName}。",
                "current-newer" => $"当前版本 {CurrentVersion} 高于发布版本 {release.TagName}。",
                _ => "已是最新版本。"
            };
            (string? installerUrl, string? installerFileName, long? installerSize, string? installerSha256) = ExtractWindowsInstallerInfo(release);
            return await SaveResultAsync(new(
                CurrentVersion, status, message, latest, release.HtmlUrl ?? ReleasesPage, release.Body, checkedAt,
                installerUrl, installerFileName, installerSize, installerSha256), token);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return await SaveResultAsync(new(CurrentVersion, "network-error", $"无法连接更新服务：{error.Message}", null, ReleasesPage, null, checkedAt), CancellationToken.None);
        }
    }

    private async Task<UpdateCheckResult> SaveResultAsync(UpdateCheckResult result, CancellationToken token)
    {
        await using SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private }.ToString());
        await connection.OpenAsync(token);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt)
            VALUES('updates.lastCheckedAt',$checked,'string',$at),
                  ('updates.lastResult',$result,'json',$at)
            ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson,ValueType=excluded.ValueType,UpdatedAt=excluded.UpdatedAt
            """;
        command.Parameters.AddWithValueSafe("$checked", JsonSerializer.Serialize(result.CheckedAt));
        command.Parameters.AddWithValueSafe("$result", JsonSerializer.Serialize(result));
        command.Parameters.AddWithValueSafe("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(token);
        return result;
    }

    public static int CompareVersions(string current, string latest)
    {
        static int[] Parts(string value) => value.Trim().TrimStart('v', 'V').Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(new string(part.TakeWhile(char.IsDigit).ToArray()), out int number) ? number : 0).ToArray();
        int[] a = Parts(current);
        int[] b = Parts(latest);
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            int left = i < a.Length ? a[i] : 0;
            int right = i < b.Length ? b[i] : 0;
            int compare = left.CompareTo(right);
            if (compare != 0) return compare;
        }
        return 0;
    }

    internal static (string? DownloadUrl, string? FileName, long? SizeBytes, string? Sha256) ExtractWindowsInstallerInfo(GitHubRelease release)
    {
        GitHubReleaseAsset? asset = release.Assets?.FirstOrDefault(item =>
            !string.IsNullOrWhiteSpace(item.Name)
            && item.Name.Trim().EndsWith("_x64-setup.exe", StringComparison.OrdinalIgnoreCase)
            && IsTrustedGitHubDownloadUrl(item.BrowserDownloadUrl));
        if (asset is null) return (null, null, null, null);
        string fileName = Path.GetFileName(asset.Name.Trim());
        string? sha256 = NormalizeSha256(asset.Digest) ?? ExtractSha256FromReleaseBody(release.Body, fileName);
        return (asset.BrowserDownloadUrl!.Trim(), fileName, asset.Size > 0 ? asset.Size : null, sha256);
    }

    internal static bool IsTrustedGitHubDownloadUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..].Trim();
        return Regex.IsMatch(value, "^[0-9a-fA-F]{64}$") ? value.ToLowerInvariant() : null;
    }

    internal static string? ExtractSha256FromReleaseBody(string? body, string fileName)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(fileName)) return null;
        string escapedName = Regex.Escape(fileName);
        // Matches Markdown table rows like: | `Local Media Manager_3.6.2_x64-setup.exe` | 51 MB | `HEX64` |
        // or sha256sum lines like: HEX64  Local Media Manager_3.6.2_x64-setup.exe
        foreach (string line in body.Split('\n'))
        {
            if (!Regex.IsMatch(line, escapedName, RegexOptions.IgnoreCase)) continue;
            Match hex = Regex.Match(line, @"(?<![0-9a-fA-F])([0-9a-fA-F]{64})(?![0-9a-fA-F])");
            if (hex.Success) return hex.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    internal sealed record GitHubReleaseAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
        [property: JsonPropertyName("size")] long Size = 0,
        [property: JsonPropertyName("digest")] string? Digest = null);

    internal sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("assets")] IReadOnlyList<GitHubReleaseAsset>? Assets = null);
}

public sealed class DesktopUpdateInstallerService(
    MetadataProviderSettingsService? metadataSettings = null,
    Func<ProviderNetworkSettingsDto, HttpClient>? clientFactory = null,
    string? downloadRoot = null,
    bool? windowsOverride = null)
{
    private readonly object gate = new();
    private CancellationTokenSource? activeCts;
    private Task? activeTask;
    private DesktopUpdateDownloadStatus status = CreateIdleStatus();

    private bool IsWindowsSupported => windowsOverride ?? OperatingSystem.IsWindows();
    private string DownloadDirectory => downloadRoot ?? Path.Combine(Path.GetTempPath(), "LocalMediaManager", "updates");

    public DesktopUpdateDownloadStatus GetStatus()
    {
        lock (gate) return status;
    }

    public DesktopUpdateDownloadStatus StartDownload(DesktopUpdateDownloadCommand command)
    {
        if (!IsWindowsSupported)
            throw new ArgumentException("仅 Windows 桌面端支持一键下载安装更新；NAS / Docker 环境请手动更新镜像或安装包。");
        if (!UpdateCheckService.IsTrustedGitHubDownloadUrl(command.DownloadUrl))
            throw new ArgumentException("更新包下载地址必须来自官方 GitHub Release HTTPS 链接。");

        string rawName = (command.FileName ?? string.Empty).Trim();
        string safeName = Path.GetFileName(rawName);
        if (string.IsNullOrWhiteSpace(safeName)
            || !string.Equals(rawName, safeName, StringComparison.Ordinal)
            || safeName.Contains("..", StringComparison.Ordinal)
            || !safeName.EndsWith("_x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("安装包文件名无效，仅允许官方 x64 安装程序。");

        string? expectedSha256 = UpdateCheckService.NormalizeSha256(command.ExpectedSha256);
        if (expectedSha256 is null)
            throw new ArgumentException("缺少有效的 SHA-256 校验值，已拒绝自动下载，请前往 GitHub 发布页手动核对下载。");

        CancellationTokenSource nextCts = new();
        DesktopUpdateDownloadStatus snapshot;
        lock (gate)
        {
            if (activeCts is not null)
            {
                try { activeCts.Cancel(); } catch { }
            }
            activeCts = nextCts;
            status = new(
                State: "downloading",
                Version: string.IsNullOrWhiteSpace(command.Version) ? null : command.Version.Trim(),
                FileName: safeName,
                FilePath: null,
                DownloadedBytes: 0,
                TotalBytes: command.ExpectedSizeBytes > 0 ? command.ExpectedSizeBytes : null,
                Progress: 0,
                ExpectedSha256: expectedSha256,
                ActualSha256: null,
                Error: null,
                UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
            snapshot = status;
            activeTask = Task.Run(() => DownloadAndVerifyAsync(command.DownloadUrl.Trim(), safeName, expectedSha256, command.ExpectedSizeBytes, nextCts));
        }
        return snapshot;
    }

    public DesktopUpdateDownloadStatus Cancel()
    {
        lock (gate)
        {
            if (activeCts is not null)
            {
                try { activeCts.Cancel(); } catch { }
            }
            if (status.State is "downloading" or "verifying")
            {
                status = status with { State = "cancelled", Error = "已取消下载。", UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
            }
            return status;
        }
    }

    internal Task WaitForActiveDownloadForTestsAsync()
    {
        Task? running;
        lock (gate) running = activeTask;
        return running ?? Task.CompletedTask;
    }

    private async Task DownloadAndVerifyAsync(
        string downloadUrl,
        string safeName,
        string expectedSha256,
        long? expectedSizeBytes,
        CancellationTokenSource cts)
    {
        string partPath = Path.Combine(DownloadDirectory, $"{safeName}.{Guid.NewGuid():N}.part");
        string finalPath = Path.Combine(DownloadDirectory, safeName);
        CancellationToken token = cts.Token;
        try
        {
            Directory.CreateDirectory(DownloadDirectory);
            ProviderNetworkSettingsDto network = ProviderNetworkSettingsDto.Default;
            if (metadataSettings is not null)
            {
                try { network = await metadataSettings.ReadNetworkAsync(); }
                catch { network = ProviderNetworkSettingsDto.Default; }
            }
            using HttpClient client = clientFactory is not null
                ? clientFactory(network)
                : ProviderHttpClients.Create(300, network);
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.UserAgent.ParseAdd($"LocalMediaManager/{ProductVersion.Current}");

            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"下载安装包失败：HTTP {(int)response.StatusCode}");

            long? totalBytes = response.Content.Headers.ContentLength ?? (expectedSizeBytes > 0 ? expectedSizeBytes : null);
            UpdateProgress(cts, downloaded: 0, total: totalBytes, state: "downloading");

            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long downloaded = 0;
            byte[] buffer = new byte[64 * 1024];
            await using (Stream remote = await response.Content.ReadAsStreamAsync(token))
            await using (FileStream local = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                int read;
                long lastReported = 0;
                while ((read = await remote.ReadAsync(buffer, token)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), token);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;
                    if (downloaded - lastReported >= 256 * 1024 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
                    {
                        lastReported = downloaded;
                        UpdateProgress(cts, downloaded, totalBytes, "downloading");
                    }
                }
                await local.FlushAsync(token);
            }

            UpdateProgress(cts, downloaded, totalBytes ?? downloaded, "verifying");
            string actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(actualSha256),
                System.Text.Encoding.ASCII.GetBytes(expectedSha256)))
            {
                TryDeleteFile(partPath);
                SetTerminalState(cts, "failed", null, actualSha256, "安装包 SHA-256 校验不一致，已自动删除临时文件，请前往 GitHub 发布页手动核对下载。");
                return;
            }

            File.Move(partPath, finalPath, overwrite: true);
            SetTerminalState(cts, "ready", finalPath, actualSha256, null, downloaded, totalBytes ?? downloaded);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            SetTerminalState(cts, "cancelled", null, null, "已取消下载。");
        }
        catch (Exception error)
        {
            TryDeleteFile(partPath);
            SetTerminalState(cts, "failed", null, null, $"下载安装包失败：{error.Message}");
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void UpdateProgress(CancellationTokenSource cts, long downloaded, long? total, string state)
    {
        lock (gate)
        {
            if (!ReferenceEquals(activeCts, cts)) return;
            double progress = total is > 0 ? Math.Clamp(downloaded * 100d / total.Value, 0d, 100d) : 0d;
            status = status with
            {
                State = state,
                DownloadedBytes = downloaded,
                TotalBytes = total,
                Progress = state == "verifying" ? 100d : Math.Round(progress, 1),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
        }
    }

    private void SetTerminalState(
        CancellationTokenSource cts,
        string state,
        string? filePath,
        string? actualSha256,
        string? error,
        long? downloaded = null,
        long? total = null)
    {
        lock (gate)
        {
            if (!ReferenceEquals(activeCts, cts)) return;
            status = status with
            {
                State = state,
                FilePath = filePath,
                ActualSha256 = actualSha256,
                Error = error,
                DownloadedBytes = downloaded ?? status.DownloadedBytes,
                TotalBytes = total ?? status.TotalBytes,
                Progress = state == "ready" ? 100d : status.Progress,
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static DesktopUpdateDownloadStatus CreateIdleStatus() => new(
        "idle", null, null, null, 0, null, 0, null, null, null, DateTimeOffset.UtcNow.ToString("O"));
}
