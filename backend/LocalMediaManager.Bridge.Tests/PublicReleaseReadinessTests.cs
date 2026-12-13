using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class PublicReleaseReadinessTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-public-readiness-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "data", "LocalMediaManager.db");
    private string InstallRoot => Path.Combine(root, "install");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(root, "data"));
        Directory.CreateDirectory(InstallRoot);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0012_MediaStorageSettings.sql" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task FfmpegDefaultsToDisabledWhenMissingAndEnabledWhenDetectedWithoutOverwritingSavedPreference()
    {
        var missingLocator = new FfmpegLocator(Database, InstallRoot, searchEnvironmentPath: false);
        var missingService = new FfmpegPluginSettingsService(Database, missingLocator);

        FfmpegToolStatusDto missingStatus = missingLocator.Status();
        Assert.False(missingStatus.Found);
        Assert.False((await missingService.ReadAsync()).Enabled);

        string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        string pluginDir = Path.Combine(InstallRoot, "plugins", "ffmpeg");
        Directory.CreateDirectory(pluginDir);
        string fakeExe = Path.Combine(pluginDir, exeName);
        string fakeProbe = Path.Combine(pluginDir, probeName);
        await File.WriteAllBytesAsync(fakeExe, [0x00]);
        await File.WriteAllBytesAsync(fakeProbe, [0x00]);

        var presentLocator = new FfmpegLocator(Database, InstallRoot, searchEnvironmentPath: false);
        var presentService = new FfmpegPluginSettingsService(Database, presentLocator);
        Assert.True(presentLocator.Status().Found);
        Assert.True((await presentService.ReadAsync()).Enabled);

        // Saving Enabled = false must remain respected even though FFmpeg exists.
        await presentService.SaveAsync(FfmpegPluginSettingsDto.Default with { Enabled = false, ExecutablePath = fakeExe });
        Assert.False((await presentService.ReadAsync()).Enabled);
        Assert.True(presentLocator.Status(fakeExe).Found);
    }

    [Fact]
    public async Task ExternalScrapersDefaultToSafeFreshInstallStateWhilePreservingSavedConfig()
    {
        UnifiedSettingsDto defaults = SettingsDefaults.UnifiedForEnvironment(InstallRoot, Database);
        Assert.False(defaults.MetaTube.Enabled);
        Assert.True(defaults.JavBus.Enabled);
        Assert.False(defaults.Amane!.Enabled);

        // Fresh DBs initialized via InitializeFreshAsync clear 0005's legacy MetaTube seed to false.
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM AppSettings WHERE Key='metadata.metatube.enabled'";
            await cmd.ExecuteNonQueryAsync();
        }

        var providerSettings = new MetadataProviderSettingsService(Database);
        Assert.False((await providerSettings.ReadMetaTubeAsync()).Enabled);

        await providerSettings.SaveMetaTubeAsync(defaults.MetaTube with { Enabled = true, BaseUrl = "http://metatube.local:8080/" });
        MetaTubeSettingsDto saved = await providerSettings.ReadMetaTubeAsync();
        Assert.True(saved.Enabled);
        Assert.Equal("http://metatube.local:8080/", saved.BaseUrl);
    }

    [Fact]
    public void MediaDirectoryBrowserSupportsHumanReadableMountsInDockerModeWithoutWeakeningFnosMode()
    {
        string mediaRoots = Path.Combine(root, "media-roots");
        Directory.CreateDirectory(mediaRoots);

        var emptyDockerBrowser = new MediaDirectoryBrowser(null, standardDockerMode: true, rootOverride: mediaRoots);
        MediaDirectoryListing emptyListing = emptyDockerBrowser.List("/media-roots");
        Assert.False(emptyListing.Available);
        Assert.Contains("当前媒体存储尚未挂载", emptyListing.Message);

        Directory.CreateDirectory(Path.Combine(mediaRoots, "movies", "2026"));
        Directory.CreateDirectory(Path.Combine(mediaRoots, "亚洲影视"));
        Directory.CreateDirectory(Path.Combine(mediaRoots, ".hidden"));
        Directory.CreateDirectory(Path.Combine(mediaRoots, "@eaDir"));
        Directory.CreateDirectory(Path.Combine(mediaRoots, "#recycle"));

        var dockerBrowser = new MediaDirectoryBrowser(null, standardDockerMode: true, rootOverride: mediaRoots);
        MediaDirectoryListing rootListing = dockerBrowser.List("/media-roots");
        Assert.True(rootListing.Available);
        Assert.Equal(["movies", "亚洲影视"], rootListing.Directories.Select(d => d.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray());

        MediaDirectoryListing subListing = dockerBrowser.List("/media-roots/movies");
        Assert.True(subListing.Available);
        Assert.Single(subListing.Directories);
        Assert.Equal("2026", subListing.Directories[0].Name);

        Directory.CreateDirectory(Path.Combine(mediaRoots, "ce642f86180d"));
        var fnosBrowser = new MediaDirectoryBrowser(
            """{"\/vol1\/1000\/媒体资源":"/media-roots/ce642f86180d"}""",
            standardDockerMode: true, rootOverride: mediaRoots);
        MediaDirectoryListing fnosListing = fnosBrowser.List("/media-roots");
        Assert.True(fnosListing.Available);
        Assert.Contains(fnosListing.Directories, item => item.Name.Contains("媒体资源", StringComparison.Ordinal));
        Assert.DoesNotContain(fnosListing.Directories, item => item.Name == "ce642f86180d");
    }

    [Theory]
    [InlineData("/media-roots/0123456789ab", false, true)]
    [InlineData("/media-roots/movies", false, false)]
    [InlineData("/media-roots/movies", true, true)]
    [InlineData("/media-roots/亚洲影视", true, true)]
    [InlineData("/media-roots", true, false)]
    [InlineData("/media-roots/movies/sub", true, false)]
    [InlineData("/media-roots/../etc", true, false)]
    [InlineData("/media-roots/.hidden", true, false)]
    [InlineData("/data", true, false)]
    public void PermanentDeleteValidatesMediaRootsByDeployMode(string path, bool dockerMode, bool expected)
    {
        Assert.Equal(expected, PermanentFileDeletion.IsValidMediaRoot(path, dockerMode));
    }

    [Fact]
    public void RuntimeStorageInfoIdentifiesDockerComposeModeWhenFnosHostPathAbsent()
    {
        RuntimeStorageInfoDto dockerInfo = RuntimeStorageInfo.FromEnvironment("/data", "/data/MediaStorage", null, standardDockerMode: true);
        Assert.False(dockerInfo.FnosManaged);
        Assert.Equal("DockerCompose", dockerInfo.ChangeMethod);

        RuntimeStorageInfoDto desktopInfo = RuntimeStorageInfo.FromEnvironment("/data", "/data/MediaStorage", null, standardDockerMode: false);
        Assert.False(desktopInfo.FnosManaged);
        Assert.Equal("DesktopManaged", desktopInfo.ChangeMethod);
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
        return Task.CompletedTask;
    }
}
