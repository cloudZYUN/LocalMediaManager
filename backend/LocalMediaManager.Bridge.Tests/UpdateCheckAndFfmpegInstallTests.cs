using System.IO.Compression;
using System.Net;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class UpdateCheckAndFfmpegInstallTests
{
    [Fact]
    public async Task UpdateCheckServiceForwardsConfiguredManualProxyAndDetectsNewerRelease()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-update-proxy-tests", Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        string dbPath = Path.Combine(dataDir, "LocalMediaManager.db");
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            await using (var conn = new SqliteConnection($"Data Source={dbPath}")) {
                await conn.OpenAsync();
                await using var tx = await conn.BeginTransactionAsync();
                await MetadataProviderSettingsService.StoreNetworkAsync(conn, tx, new ProviderNetworkSettingsDto("Manual", "http://127.0.0.1:7890"));
                await tx.CommitAsync();
            }
            SqliteConnection.ClearAllPools();
            var settingsService = new MetadataProviderSettingsService(dbPath);

            ProviderNetworkSettingsDto? observedNetwork = null;
            var fallbackHttp = new HttpClient(new StubMessageHandler(_ => throw new InvalidOperationException("Should use network-aware client")));
            var service = new UpdateCheckService(
                fallbackHttp,
                dbPath,
                settingsService,
                network => {
                    observedNetwork = network;
                    return new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent("""{"tag_name":"v9.9.9","html_url":"https://github.com/example/releases/v9.9.9","body":"notes"}""", Encoding.UTF8, "application/json"),
                    }));
                });

            UpdateCheckResult result = await service.CheckAsync();
            Assert.NotNull(observedNetwork);
            Assert.Equal("Manual", observedNetwork!.ProxyMode);
            Assert.Equal("http://127.0.0.1:7890", observedNetwork.ProxyUrl);
            Assert.Equal("update-available", result.Status);
            Assert.Equal("9.9.9", result.LatestVersion);
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstallServiceExtractsExecutablesAndAutoEnablesSettings()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-ffmpeg-install-tests", Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(root, "data");
        string installRoot = Path.Combine(root, "app");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installRoot);
        string dbPath = Path.Combine(dataDir, "LocalMediaManager.db");
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            byte[] archiveBytes = BuildZipArchive(
                ("ffmpeg-2026-essentials/bin/ffmpeg.exe", Encoding.UTF8.GetBytes("FAKE-FFMPEG")),
                ("ffmpeg-2026-essentials/bin/ffprobe.exe", Encoding.UTF8.GetBytes("FAKE-FFPROBE")),
                ("ffmpeg-2026-essentials/README.txt", Encoding.UTF8.GetBytes("ignore")));

            var locator = new FfmpegLocator(dbPath, installRoot, searchEnvironmentPath: false);
            var ffmpegSettings = new FfmpegPluginSettingsService(dbPath, locator);
            var metadataSettings = new MetadataProviderSettingsService(dbPath);
            var installer = new FfmpegInstallService(
                locator,
                ffmpegSettings,
                metadataSettings,
                _ => new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(archiveBytes),
                })),
                allowNonWindowsForTests: true);

            FfmpegInstallResultDto result = await installer.InstallWindowsAsync("https://example.invalid/ffmpeg.zip");

            Assert.True(result.Status.Found);
            Assert.True(result.Settings.Enabled);
            string expectedDir = Path.Combine(installRoot, "plugins", "ffmpeg");
            Assert.Equal("FAKE-FFMPEG", await File.ReadAllTextAsync(Path.Combine(expectedDir, "ffmpeg.exe")));
            Assert.Equal("FAKE-FFPROBE", await File.ReadAllTextAsync(Path.Combine(expectedDir, "ffprobe.exe")));
            Assert.False(File.Exists(Path.Combine(expectedDir, "README.txt")));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FfmpegInstallServiceRejectsArchiveMissingFfmpegExecutable()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-ffmpeg-invalid-zip", Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(root, "data");
        string installRoot = Path.Combine(root, "app");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(installRoot);
        string dbPath = Path.Combine(dataDir, "LocalMediaManager.db");
        try {
            await DatabaseUpgradeRunner.InitializeFreshAsync(root);
            byte[] archiveBytes = BuildZipArchive(("docs/README.txt", Encoding.UTF8.GetBytes("no binary")));

            var locator = new FfmpegLocator(dbPath, installRoot, searchEnvironmentPath: false);
            var installer = new FfmpegInstallService(
                locator,
                new FfmpegPluginSettingsService(dbPath, locator),
                new MetadataProviderSettingsService(dbPath),
                _ => new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(archiveBytes),
                })),
                allowNonWindowsForTests: true);

            await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallWindowsAsync("https://example.invalid/bad.zip"));
        } finally {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UpdateCheckExtractsWindowsInstallerAssetAndSha256FromDigestOrReleaseBody()
    {
        const string expectedHash = "ce2cf5c825486341104a8cb459f80de8c4d2eae68ca8c32e229c92e9050337ef";
        var releaseWithBody = new UpdateCheckService.GitHubRelease(
            "v3.6.3",
            "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/tag/v3.6.3",
            $"| `Local Media Manager_3.6.3_x64-setup.exe` | 51,202,225 bytes | `{expectedHash.ToUpperInvariant()}` |",
            [new("Local Media Manager_3.6.3_x64-setup.exe", "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/Local.Media.Manager_3.6.3_x64-setup.exe", 51202225, null)]);
        var fromBody = UpdateCheckService.ExtractWindowsInstallerInfo(releaseWithBody);
        Assert.Equal("Local Media Manager_3.6.3_x64-setup.exe", fromBody.FileName);
        Assert.Equal(expectedHash, fromBody.Sha256);

        var releaseWithDigest = new UpdateCheckService.GitHubRelease(
            "v3.6.3",
            "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/tag/v3.6.3",
            "no checksum table",
            [new("Local Media Manager_3.6.3_x64-setup.exe", "https://objects.githubusercontent.com/assets/setup.exe", 1234, "sha256:" + expectedHash)]);
        var fromDigest = UpdateCheckService.ExtractWindowsInstallerInfo(releaseWithDigest);
        Assert.Equal(expectedHash, fromDigest.Sha256);
    }

    [Fact]
    public async Task DesktopUpdateInstallerVerifiesSha256AndDeletesTamperedDownload()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lmm-update-dl-tests", Guid.NewGuid().ToString("N"));
        try {
            byte[] payload = Encoding.UTF8.GetBytes("FAKE-NSIS-INSTALLER-PAYLOAD-v3.6.3");
            string validSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
            string wrongSha = new string('a', 64);

            var okService = new DesktopUpdateInstallerService(
                clientFactory: _ => new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(payload),
                })),
                downloadRoot: tempDir,
                windowsOverride: true);

            okService.StartDownload(new(
                "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/LocalMediaManager_3.6.3_x64-setup.exe",
                "LocalMediaManager_3.6.3_x64-setup.exe",
                validSha,
                "3.6.3",
                payload.Length));
            await okService.WaitForActiveDownloadForTestsAsync();
            DesktopUpdateDownloadStatus ready = okService.GetStatus();
            Assert.Equal("ready", ready.State);
            Assert.Equal(validSha, ready.ActualSha256);
            Assert.NotNull(ready.FilePath);
            Assert.True(File.Exists(ready.FilePath!));

            // Tampered / mismatched SHA must fail-closed and delete partial file
            var badService = new DesktopUpdateInstallerService(
                clientFactory: _ => new HttpClient(new StubMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(payload),
                })),
                downloadRoot: Path.Combine(tempDir, "bad"),
                windowsOverride: true);
            badService.StartDownload(new(
                "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/LocalMediaManager_3.6.3_x64-setup.exe",
                "LocalMediaManager_3.6.3_x64-setup.exe",
                wrongSha,
                "3.6.3",
                payload.Length));
            await badService.WaitForActiveDownloadForTestsAsync();
            DesktopUpdateDownloadStatus failed = badService.GetStatus();
            Assert.Equal("failed", failed.State);
            Assert.Contains("SHA-256", failed.Error ?? "");
            Assert.Empty(Directory.GetFiles(Path.Combine(tempDir, "bad")));
        } finally {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopUpdateInstallerRejectsUntrustedHostInvalidShaOrNonWindows()
    {
        string validSha = new string('b', 64);
        var linuxService = new DesktopUpdateInstallerService(windowsOverride: false);
        Assert.Throws<ArgumentException>(() => linuxService.StartDownload(new(
            "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/a_x64-setup.exe",
            "a_x64-setup.exe", validSha)));

        var winService = new DesktopUpdateInstallerService(windowsOverride: true);
        Assert.Throws<ArgumentException>(() => winService.StartDownload(new(
            "https://evil.example.com/a_x64-setup.exe", "a_x64-setup.exe", validSha)));
        Assert.Throws<ArgumentException>(() => winService.StartDownload(new(
            "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/a_x64-setup.exe",
            "../evil_x64-setup.exe", validSha)));
        Assert.Throws<ArgumentException>(() => winService.StartDownload(new(
            "https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases/download/v3.6.3/a_x64-setup.exe",
            "a_x64-setup.exe", "not-a-sha")));
    }

    private static byte[] BuildZipArchive(params (string EntryName, byte[] Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) {
            foreach ((string name, byte[] content) in files) {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream entryStream = entry.Open();
                entryStream.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
