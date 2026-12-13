using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class SettingsSaveCoordinatorTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-settings-save-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "settings.db");
    private string LegacyDatabase => Path.Combine(root, "legacy.db");
    private string InstallRoot => Path.Combine(root, "Local Media Manager Next");
    private string DocumentsRoot => Path.Combine(root, "Documents");
    private SettingsSaveCoordinator coordinator = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in new[] { "0001_InitialSchema.sql", "0003_UserStateAuditAndRatingMemory.sql", "0004_LibraryScanWorkflow.sql", "0005_MetadataSyncWorkflow.sql", "0006_ImageAssetWorkflow.sql", "0007_NfoWorkflow.sql", "0008_FileOrganizerWorkflow.sql", "0009_PlaybackSettings.sql", "0010_DeletedMovieRatings.sql", "0011_RemoveRatingRetentionClearSetting.sql", "0012_MediaStorageSettings.sql" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", file));
            await command.ExecuteNonQueryAsync();
        }
        Directory.CreateDirectory(InstallRoot);
        Directory.CreateDirectory(DocumentsRoot);
        coordinator = new SettingsSaveCoordinator(Database,
            InstallRoot,
            LegacyDatabase,
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, InstallRoot)),
            new PlaybackSettingsService(Database, LegacyDatabase));
        Directory.CreateDirectory(SettingsDefaults.MediaStorageForEnvironment(InstallRoot, Database).RootPath);
    }

    [Fact]
    public async Task UnifiedSettingsLoadMatchesDefaultsForFreshDatabase()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AppSettings SET ValueJson='false' WHERE Key='metadata.metatube.enabled'";
            await cmd.ExecuteNonQueryAsync();
        }
        UnifiedSettingsDto defaults = SettingsSaveCoordinator.Defaults(Database, InstallRoot);
        UnifiedSettingsDto loaded = await coordinator.ReadAsync();

        Assert.Equal(defaults.MetaTube, loaded.MetaTube);
        Assert.Equal(defaults.Nfo, loaded.Nfo);
        Assert.Equal(defaults.Appearance, loaded.Appearance);
        Assert.Equal(defaults.MediaStorage, loaded.MediaStorage);
        Assert.Equal(defaults.MovieWallDisplay, loaded.MovieWallDisplay);
        Assert.Equal(defaults.Scan, loaded.Scan);
        Assert.Equal(defaults.Rename, loaded.Rename);
    }

    [Fact]
    public async Task RenameSettingsPersistThroughUnifiedSaveAndAllowPlusSeparator()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        RenameSettingsDto rename = current.Rename! with {
            InformationSeparator = "+",
            ListSeparator = "+",
            Template = "{VID}+{Title}"
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(current with { Rename = rename });
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Contains("rename", result.ChangedFields);
        Assert.Equal("+", saved.Rename!.InformationSeparator);
        Assert.Equal("+", saved.Rename.ListSeparator);
        Assert.Equal("{VID}+{Title}", saved.Rename.Template);
    }

    [Fact]
    public async Task SplitRenameRulesCustomNoiseAliasesAndLearnRulesPersistThroughUnifiedSave()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        RenameSettingsDto updated = current.Rename! with {
            UncodedTemplate = "{Title}+{Label}",
            SkipUncodedMovies = true,
            CleanNoiseWords = true,
            StripMeaninglessSymbols = false,
            EnableGibberishNumbering = true,
            GibberishPrefix = "短片",
            GibberishDigits = 4,
            PrependFolderForFolderLibrary = true,
            MaxTitleWidth = 36,
            SyncEditedTitleOnRename = true,
            AutoLinkDetectedActorsOnRename = false,
            CustomNoiseWords = ["推特极品", "【最新】"],
            CustomAliasRules = [new("太子极品探花", "太子探花")]
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(current with { Rename = updated });
        UnifiedSettingsDto loaded = await coordinator.ReadAsync();

        Assert.Contains("rename", result.ChangedFields);
        Assert.Equal("{Title}+{Label}", loaded.Rename!.UncodedTemplate);
        Assert.True(loaded.Rename.SkipUncodedMovies);
        Assert.False(loaded.Rename.StripMeaninglessSymbols);
        Assert.Equal("短片", loaded.Rename.GibberishPrefix);
        Assert.Equal(4, loaded.Rename.GibberishDigits);
        Assert.Equal(36, loaded.Rename.MaxTitleWidth);
        Assert.False(loaded.Rename.AutoLinkDetectedActorsOnRename);
        Assert.Equal(["推特极品", "【最新】"], loaded.Rename.CustomNoiseWords);
        Assert.Equal([new RenameAliasRuleDto("太子极品探花", "太子探花")], loaded.Rename.CustomAliasRules);

        var renameService = new RenameSettingsService(Database);
        RenameSettingsDto learned = await renameService.LearnRulesAsync([
            new("noise", "自制广告"),
            new("noise", "推特极品"), // duplicate, should not add twice
            new("alias", "欧美厂牌精选", "欧美精选")
        ]);
        Assert.Equal(["推特极品", "【最新】", "自制广告"], learned.CustomNoiseWords);
        Assert.Equal([new("太子极品探花", "太子探花"), new("欧美厂牌精选", "欧美精选")], learned.CustomAliasRules);
    }

    [Fact]
    public async Task MultipleCategoriesSaveInSingleCoordinatorCall()
    {
        string nfoDir = Path.Combine(root, "nfo");
        Directory.CreateDirectory(nfoDir);
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with
        {
            MetaTube = new(false, "http://localhost:8080", 500, false, true, false, false),
            Nfo = new("SeparateFile", nfoDir, true, false),
            Appearance = new("light"),
            MediaStorage = current.MediaStorage with { PostersDirectory = "Covers" },
            MovieWallDisplay = new("landscape", "large", "fanart", "thumbnail", "list"),
            Search = new("rating", "all"),
            DataBackup = new(true, 7, 20),
            Scan = new(128),
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Contains("metaTube", result.ChangedFields);
        Assert.Contains("nfo", result.ChangedFields);
        Assert.Contains("appearance", result.ChangedFields);
        Assert.Contains("mediaStorage", result.ChangedFields);
        Assert.Contains("movieWallDisplay", result.ChangedFields);
        Assert.Contains("search", result.ChangedFields);
        Assert.Contains("dataBackup", result.ChangedFields);
        Assert.Contains("scan", result.ChangedFields);
        Assert.False(saved.MetaTube.Enabled);
        Assert.Equal(180, saved.MetaTube.TimeoutSeconds);
        Assert.Equal(Path.GetFullPath(nfoDir), saved.Nfo.OutputDirectory);
        Assert.True(saved.MetaTube.WriteNfo);
        Assert.True(saved.Nfo.IncludeImages);
        Assert.Equal("light", saved.Appearance.ThemeMode);
        Assert.Equal("Covers", saved.MediaStorage.PostersDirectory);
        Assert.Equal("landscape", saved.MovieWallDisplay.PosterOrientation);
        Assert.Equal("large", saved.MovieWallDisplay.PosterSize);
        Assert.Equal("fanart", saved.MovieWallDisplay.WallImageSource);
        Assert.Equal("thumbnail", saved.MovieWallDisplay.DetailImageSource);
        Assert.Equal("list", saved.MovieWallDisplay.DefaultViewMode);
        Assert.Equal("rating", saved.Search.DefaultSort);
        Assert.Equal("all", saved.Search.DefaultFilter);
        Assert.Equal(7, saved.DataBackup.FrequencyDays);
        Assert.Equal(20, saved.DataBackup.RetentionCount);
        Assert.Equal(128, saved.Scan.MinFileSizeMb);
    }

    [Fact]
    public async Task ProviderNetworkAndMirrorUrlsPersistThroughUnifiedSave()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with
        {
            ProviderNetwork = new("Manual", "http://127.0.0.1:7890"),
            JavBus = current.JavBus with { MirrorUrls = ["https://bus.example/"] },
            Minnano = current.Minnano! with { MirrorUrls = ["https://minnano.example/"] },
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Contains("providerNetwork", result.ChangedFields);
        Assert.Contains("javBus", result.ChangedFields);
        Assert.Contains("minnano", result.ChangedFields);
        Assert.Equal(new("Manual", "http://127.0.0.1:7890"), saved.ProviderNetwork);
        Assert.Equal(["https://bus.example/"], saved.JavBus.MirrorUrls);
        Assert.Equal(["https://minnano.example/"], saved.Minnano!.MirrorUrls);
    }

    [Fact]
    public async Task LegacySettingsMigrateOnceWithoutOverwritingNewValues()
    {
        await CreateLegacySettingsAsync("""
            {
              "ScanConfig": { "MinFileSize": 321 },
              "WindowConfig.Settings": { "CloseToTaskBar": true, "CurrentLanguage": "zh-CN", "SaveInfoToNFO": true },
              "DownloadConfig": { "AutoDownloadAfterScan": false },
              "ProxyConfig": { "HttpTimeout": 60 }
            }
            """);
        UnifiedSettingsDto first = await coordinator.ReadAsync();

        Assert.Equal(321, first.Scan.MinFileSizeMb);
        Assert.Equal("minimizeToTray", first.System.CloseBehavior);
        Assert.Equal("zh-CN", first.System.Language);
        Assert.True(first.MetaTube.WriteNfo);
        Assert.False(first.MetaTube.AutoExecute);
        Assert.Equal(60, first.MetaTube.TimeoutSeconds);

        UnifiedSettingsDto changed = first with { Scan = new(12), System = first.System with { CloseBehavior = "exit" } };
        await coordinator.SaveAsync(changed);
        UnifiedSettingsDto second = await coordinator.ReadAsync();
        UnifiedSettingsDto third = await coordinator.ReadAsync();

        Assert.Equal(12, second.Scan.MinFileSizeMb);
        Assert.Equal("exit", second.System.CloseBehavior);
        Assert.Equal(second, third);
    }

    [Fact]
    public async Task LegacySettingsMigrationToleratesBrokenConfig()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyDatabase)!);
        await using (var legacy = new SqliteConnection($"Data Source={LegacyDatabase}")) {
            await legacy.OpenAsync();
            await using var create = legacy.CreateCommand();
            create.CommandText = "CREATE TABLE app_configs(ConfigName TEXT PRIMARY KEY, ConfigValue TEXT); INSERT INTO app_configs(ConfigName,ConfigValue) VALUES('ScanConfig','{bad json')";
            await create.ExecuteNonQueryAsync();
        }

        UnifiedSettingsDto loaded = await coordinator.ReadAsync();

        Assert.Equal(0, loaded.Scan.MinFileSizeMb);
    }

    [Theory]
    [InlineData("portrait", "small", "portrait", "small")]
    [InlineData("landscape", "medium", "landscape", "medium")]
    [InlineData("landscape", "large", "landscape", "large")]
    [InlineData("bad", "huge", "portrait", "medium")]
    public async Task MovieWallDisplaySettingsPersistAndNormalize(string orientation, string size, string expectedOrientation, string expectedSize)
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with { MovieWallDisplay = new(orientation, size) };

        await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Equal(expectedOrientation, saved.MovieWallDisplay.PosterOrientation);
        Assert.Equal(expectedSize, saved.MovieWallDisplay.PosterSize);
    }

    [Fact]
    public async Task MovieWallBrowseModeAndCardScalePersistWithoutBeingDropped()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with { MovieWallDisplay = current.MovieWallDisplay with { BrowseMode = "waterfall", CardScale = 87 } };

        await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Equal("waterfall", saved.MovieWallDisplay.BrowseMode);
        Assert.Equal(87, saved.MovieWallDisplay.CardScale);
    }

    [Fact]
    public async Task SystemSettingsAutoCheckUpdatesDefaultsToTrueAndCanBeDisabled()
    {
        UnifiedSettingsDto initial = await coordinator.ReadAsync();
        Assert.True(initial.System.AutoCheckUpdates);

        UnifiedSettingsDto draft = initial with
        {
            System = initial.System with { AutoCheckUpdates = false },
        };
        await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();
        Assert.False(saved.System.AutoCheckUpdates);
    }

    [Fact]
    public async Task SystemSettingsPersistAndNormalize()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with
        {
            System = new("en-US", "minimizeToTray", true, false, true, "2026-07-19T00:00:00Z"),
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Contains("system", result.ChangedFields);
        Assert.Equal("system", saved.System.Language);
        Assert.Equal("minimizeToTray", saved.System.CloseBehavior);
        Assert.True(saved.System.StartMinimizedToTray);
        Assert.False(saved.System.GlobalShortcutsEnabled);
        Assert.True(saved.System.AutoCheckUpdates);
    }

    [Fact]
    public async Task FailedSaveDoesNotPartiallyPersistEarlierFields()
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with
        {
            MetaTube = before.MetaTube with { Enabled = false },
            Playback = new(Path.Combine(root, "missing-player.exe"), false),
        };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        UnifiedSettingsDto after = await coordinator.ReadAsync();
        Assert.Equal(before.MetaTube, after.MetaTube);
        Assert.Equal(before.Playback, after.Playback);
    }

    [Fact]
    public async Task MediaStorageCanPersistWithUnifiedSettings()
    {
        string mediaRoot = Path.Combine(root, "custom-media");
        Directory.CreateDirectory(mediaRoot);
        UnifiedSettingsDto draft = (await coordinator.ReadAsync()) with
        {
            MediaStorage = new(mediaRoot, "Posters2", "Thumbs2", "Fanart2", "Previews2", "Shots2", "WallCrops2", "Gifs2", "Nfos2", "{MovieCode}", "{MovieCode}-{MovieTitle}"),
        };

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Contains("mediaStorage", result.ChangedFields);
        Assert.Equal(Path.GetFullPath(mediaRoot), saved.MediaStorage.RootPath);
        Assert.Equal("Thumbs2", saved.MediaStorage.ThumbnailsDirectory);
        Assert.Equal("{MovieCode}-{MovieTitle}", saved.MediaStorage.FileNameTemplate);
    }

    [Fact]
    public async Task BackupDirectoryCanPersistAndMustBeWritable()
    {
        string backupRoot = Path.Combine(root, "custom-backups");
        Directory.CreateDirectory(backupRoot);
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = current with
        {
            DataBackup = current.DataBackup with { BackupDirectory = backupRoot },
        };

        await coordinator.SaveAsync(draft);
        UnifiedSettingsDto saved = await coordinator.ReadAsync();

        Assert.Equal(Path.GetFullPath(backupRoot), saved.DataBackup.BackupDirectory);
    }

    [Fact]
    public async Task JavBusCookieCanBeExplicitlyReplacedOrCleared()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        await coordinator.SaveAsync(current with
        {
            JavBus = current.JavBus with { Cookie = "old-cookie", CookieUpdateRequested = true },
        });
        Assert.Equal("old-cookie", (await coordinator.ReadAsync()).JavBus.Cookie);

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync((await coordinator.ReadAsync()) with
        {
            JavBus = current.JavBus with { Cookie = "new-cookie", CookieUpdateRequested = true },
        });
        Assert.False(result.Settings.JavBus.CookieUpdateRequested);
        Assert.Equal("new-cookie", (await coordinator.ReadAsync()).JavBus.Cookie);

        await coordinator.SaveAsync((await coordinator.ReadAsync()) with
        {
            JavBus = current.JavBus with { Cookie = "", CookieUpdateRequested = true },
        });
        Assert.Equal("", (await coordinator.ReadAsync()).JavBus.Cookie);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MediaStorageRejectsEmptyRoot(string rootPath)
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { RootPath = rootPath } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        UnifiedSettingsDto after = await coordinator.ReadAsync();
        Assert.Equal(before.MediaStorage, after.MediaStorage);
    }

    [Fact]
    public async Task MediaStorageRejectsRootThatPointsToFile()
    {
        string file = Path.Combine(root, "not-a-directory.txt");
        await File.WriteAllTextAsync(file, "x");
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { RootPath = file } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);
    }

    [Fact]
    public async Task MediaStorageRejectsIllegalWindowsRootPath()
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { RootPath = Path.Combine(root, "bad<name") } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);
    }

    [Theory]
    [InlineData("C:\\Absolute")]
    [InlineData("..")]
    [InlineData("Posters\\Nested")]
    [InlineData("CON")]
    public async Task MediaStorageRejectsInvalidRelativeDirectories(string directory)
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { PostersDirectory = directory } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);
    }

    [Fact]
    public async Task MediaStorageRejectsDuplicateResourceDirectories()
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { PostersDirectory = "Same", ThumbnailsDirectory = "same" } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-name")]
    [InlineData("{Unknown}")]
    [InlineData("CON")]
    public async Task MediaStorageRejectsInvalidTemplates(string template)
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with { MediaStorage = before.MediaStorage with { MovieFolderTemplate = template } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);
    }

    [Fact]
    public async Task MediaStorageMissingRootRequiresExplicitCreate()
    {
        string missingRoot = Path.Combine(root, "new-media-root");
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto draft = before with { MediaStorage = before.MediaStorage with { RootPath = missingRoot } };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(draft));
        Assert.False(Directory.Exists(missingRoot));
        Assert.Equal(before.MediaStorage, (await coordinator.ReadAsync()).MediaStorage);

        UnifiedSettingsSaveResult result = await coordinator.SaveAsync(draft, createMissingMediaStorageRoot: true);

        Assert.True(Directory.Exists(missingRoot));
        Assert.Contains("mediaStorage", result.ChangedFields);
        Assert.Equal(Path.GetFullPath(missingRoot), (await coordinator.ReadAsync()).MediaStorage.RootPath);
    }

    [Fact]
    public async Task MediaStorageInvalidSaveDoesNotPartiallyPersistOtherCategories()
    {
        UnifiedSettingsDto before = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = before with
        {
            Appearance = new("light"),
            MediaStorage = before.MediaStorage with { PostersDirectory = ".." },
        };

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        UnifiedSettingsDto after = await coordinator.ReadAsync();
        Assert.Equal(before.Appearance, after.Appearance);
        Assert.Equal(before.MediaStorage, after.MediaStorage);
    }

    [Fact]
    public async Task DefaultsAreDraftUntilExplicitSave()
    {
        UnifiedSettingsDto modified = (await coordinator.ReadAsync()) with
        {
            Appearance = new("light"),
        };
        await coordinator.SaveAsync(modified);
        UnifiedSettingsDto defaults = SettingsSaveCoordinator.Defaults(Database, InstallRoot);

        UnifiedSettingsDto beforeSave = await coordinator.ReadAsync();
        Assert.NotEqual(defaults.Appearance, beforeSave.Appearance);

        await coordinator.SaveAsync(defaults);
        UnifiedSettingsDto afterSave = await coordinator.ReadAsync();
        Assert.Equal(defaults.Appearance, afterSave.Appearance);
        Assert.Equal(defaults.MediaStorage, afterSave.MediaStorage);
    }

    [Fact]
    public void MediaStorageDefaultFollowsInstallRoot()
    {
        string installA = Path.Combine(root, "AppA", "Local Media Manager");
        string installB = Path.Combine(root, "AppB", "Local Media Manager");
        Directory.CreateDirectory(installA);
        Directory.CreateDirectory(installB);

        MediaStorageSettingsDto first = SettingsDefaults.MediaStorageForEnvironment(installA, Database, DocumentsRoot, _ => true);
        MediaStorageSettingsDto second = SettingsDefaults.MediaStorageForEnvironment(installB, Database, DocumentsRoot, _ => true);

        Assert.Equal(Path.Combine(root, "AppA", "Local Media Manager Data", "MediaStorage"), first.RootPath);
        Assert.Equal(Path.Combine(root, "AppB", "Local Media Manager Data", "MediaStorage"), second.RootPath);
        Assert.False(first.UsingFallbackDefault);
        Assert.False(second.UsingFallbackDefault);
    }

    [Fact]
    public void MediaStorageDefaultCanResolveDifferentDriveInstallRoot()
    {
        MediaStorageSettingsDto defaults = SettingsDefaults.MediaStorageForEnvironment(@"E:\Apps\Local Media Manager", Database, DocumentsRoot, _ => true);

        Assert.Equal(@"E:\Apps\Local Media Manager Data\MediaStorage", defaults.RootPath);
        Assert.False(defaults.UsingFallbackDefault);
    }

    [Fact]
    public void MediaStorageDefaultFallsBackFromProgramFiles()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles)) return;
        string install = Path.Combine(programFiles, "Local Media Manager");

        MediaStorageSettingsDto defaults = SettingsDefaults.MediaStorageForEnvironment(install, Database, DocumentsRoot, _ => true);

        Assert.Equal(Path.Combine(DocumentsRoot, "Local Media Manager", "MediaStorage"), defaults.RootPath);
        Assert.True(defaults.UsingFallbackDefault);
    }

    [Fact]
    public void MediaStorageDefaultFallsBackWhenBesideDataRootIsNotWritable()
    {
        string install = Path.Combine(root, "Apps", "Local Media Manager");

        MediaStorageSettingsDto defaults = SettingsDefaults.MediaStorageForEnvironment(install, Database, DocumentsRoot, _ => false);

        Assert.Equal(Path.Combine(DocumentsRoot, "Local Media Manager", "MediaStorage"), defaults.RootPath);
        Assert.True(defaults.UsingFallbackDefault);
    }

    [Fact]
    public async Task MediaStorageSavedUserRootHasHighestPriority()
    {
        string customRoot = Path.Combine(root, "custom-root");
        Directory.CreateDirectory(customRoot);
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        await coordinator.SaveAsync(current with { MediaStorage = current.MediaStorage with { RootPath = customRoot } });
        string movedInstallRoot = Path.Combine(root, "Moved", "Local Media Manager");
        Directory.CreateDirectory(movedInstallRoot);
        var movedCoordinator = new SettingsSaveCoordinator(Database,
            movedInstallRoot,
            LegacyDatabase,
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, movedInstallRoot)),
            new PlaybackSettingsService(Database, LegacyDatabase));

        UnifiedSettingsDto loaded = await movedCoordinator.ReadAsync();

        Assert.Equal(Path.GetFullPath(customRoot), loaded.MediaStorage.RootPath);
        Assert.False(loaded.MediaStorage.UsingFallbackDefault);
    }

    [Fact]
    public async Task EmptyMediaStorageRootReturnsRuntimeDefault()
    {
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE AppSettings SET ValueJson='\"\"' WHERE Key='mediaStorage.rootPath'";
        await command.ExecuteNonQueryAsync();

        UnifiedSettingsDto loaded = await coordinator.ReadAsync();

        Assert.Equal(Path.Combine(root, "Local Media Manager Next Data", "MediaStorage"), loaded.MediaStorage.RootPath);
        Assert.False(loaded.MediaStorage.UsingFallbackDefault);
    }

    [Fact]
    public async Task MediaStorageMigrationDoesNotSeedFixedAbsoluteRoot()
    {
        string migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0012_MediaStorageSettings.sql"));

        Assert.Contains("('mediaStorage.rootPath','\"\"'", migration);
        Assert.DoesNotContain("D:\\", migration);
        Assert.DoesNotContain("C:\\", migration);
        Assert.DoesNotContain("Local Media Manager Next Data", migration);
    }

    [Fact]
    public void MediaStorageDefaultsEndpointValueCanBeUsedAsDraftDefault()
    {
        string install = Path.Combine(root, "E-Apps", "Local Media Manager");
        Directory.CreateDirectory(install);
        MediaStorageSettingsDto defaults = SettingsDefaults.MediaStorageForEnvironment(install, Database, DocumentsRoot, _ => true);
        UnifiedSettingsDto endpointDefaults = SettingsSaveCoordinator.Defaults(Database, install);

        Assert.Equal(defaults.RootPath, endpointDefaults.MediaStorage.RootPath);
        Assert.Equal(defaults.PostersDirectory, endpointDefaults.MediaStorage.PostersDirectory);
    }

    [Fact]
    public async Task PlaybackNonDefaultRejectsMissingExecutableAndUseSystemDefaultClearsValidation()
    {
        UnifiedSettingsDto current = await coordinator.ReadAsync();
        UnifiedSettingsDto invalid = current with {
            Playback = current.Playback with { UseSystemDefault = false, PlayerPath = Path.Combine(root, "missing-player.exe") },
        };
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(invalid));

        UnifiedSettingsDto reset = current with {
            Playback = current.Playback with { UseSystemDefault = true, PlayerPath = "" },
        };
        UnifiedSettingsSaveResult ok = await coordinator.SaveAsync(reset);
        Assert.True(ok.Settings.Playback.UseSystemDefault);
    }

    [Fact]
    public async Task SubtitleAutoManageDefaultsOffWithCopyModeAndMigratesManagedSubtitlesWithRoot()
    {
        UnifiedSettingsDto fresh = await coordinator.ReadAsync();
        Assert.False(fresh.MediaStorage.SubtitleAutoManageEnabled);
        Assert.Equal("copy", fresh.MediaStorage.SubtitleAutoManageMode);

        string oldRoot = fresh.MediaStorage.RootPath;
        string managedSubDir = Path.Combine(oldRoot, "SSIS-777", "subtitles");
        Directory.CreateDirectory(managedSubDir);
        string oldSubPath = Path.Combine(managedSubDir, "SSIS-777.chs.srt");
        const string subContent = "1\n00:00:01,000 --> 00:00:03,000\n迁移测试\n";
        await File.WriteAllTextAsync(oldSubPath, subContent);

        UnifiedSettingsSaveResult invalidModeNormalized = await coordinator.SaveAsync(fresh with {
            MediaStorage = fresh.MediaStorage with {
                SubtitleAutoManageEnabled = true,
                SubtitleAutoManageMode = "invalid-mode",
            },
        });
        Assert.True(invalidModeNormalized.Settings.MediaStorage.SubtitleAutoManageEnabled);
        Assert.Equal("copy", invalidModeNormalized.Settings.MediaStorage.SubtitleAutoManageMode);

        string newRoot = Path.Combine(root, "MigratedMediaStorage");
        Directory.CreateDirectory(newRoot);
        UnifiedSettingsSaveResult migrated = await coordinator.SaveAsync(invalidModeNormalized.Settings with {
            MediaStorage = invalidModeNormalized.Settings.MediaStorage with {
                RootPath = newRoot,
                SubtitleAutoManageMode = "move",
            },
        });
        Assert.True(migrated.Settings.MediaStorage.SubtitleAutoManageEnabled);
        Assert.Equal("move", migrated.Settings.MediaStorage.SubtitleAutoManageMode);

        string migratedSubPath = Path.Combine(newRoot, "SSIS-777", "subtitles", "SSIS-777.chs.srt");
        Assert.True(File.Exists(migratedSubPath));
        Assert.Equal(subContent, await File.ReadAllTextAsync(migratedSubPath));

        var resolver = new MediaStoragePathResolver(Database, InstallRoot);
        MediaStorageSettingsDto resolved = await resolver.GetSettingsAsync();
        Assert.True(resolved.SubtitleAutoManageEnabled);
        Assert.Equal("move", resolved.SubtitleAutoManageMode);
    }

    [Fact]
    public async Task ConfiguredImageRootOverridesDefaultMediaStorageWhenNotSaved()
    {
        string configuredRoot = Path.Combine(root, "ConfiguredNasMediaStorage");
        Directory.CreateDirectory(configuredRoot);
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM AppSettings WHERE Key = 'mediaStorage.rootPath'";
            await del.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var overridden = new SettingsSaveCoordinator(
            Database,
            InstallRoot,
            LegacyDatabase,
            new MetadataProviderSettingsService(Database),
            new NfoService(Database, new MediaStoragePathResolver(Database, InstallRoot)),
            new PlaybackSettingsService(Database, LegacyDatabase),
            configuredImageRoot: configuredRoot);

        UnifiedSettingsDto settings = await overridden.ReadAsync();
        Assert.Equal(Path.GetFullPath(configuredRoot), Path.GetFullPath(settings.MediaStorage.RootPath));
    }

    [Fact]
    public async Task ReadAsyncToleratesMissingBackupDirectoryWhileSaveStillValidates()
    {
        string missingBackupDir = Path.Combine(root, "unmounted-nas-backup", "sub");
        await using (var conn = new SqliteConnection($"Data Source={Database}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO AppSettings (Key, ValueJson, ValueType, UpdatedAt)
                VALUES ('dataBackup.enabled', 'true', 'boolean', CURRENT_TIMESTAMP),
                       ('dataBackup.backupDirectory', @dir, 'string', CURRENT_TIMESTAMP)
                ON CONFLICT(Key) DO UPDATE SET ValueJson = excluded.ValueJson, ValueType = excluded.ValueType, UpdatedAt = excluded.UpdatedAt;
                """;
            cmd.Parameters.AddWithValue("@dir", JsonSerializer.Serialize(missingBackupDir + Path.DirectorySeparatorChar));
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        UnifiedSettingsDto read = await coordinator.ReadAsync();
        Assert.True(read.DataBackup.Enabled);
        Assert.Equal(missingBackupDir, read.DataBackup.BackupDirectory);

        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.SaveAsync(read));
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    private async Task CreateLegacySettingsAsync(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyDatabase)!);
        await using var legacy = new SqliteConnection($"Data Source={LegacyDatabase}");
        await legacy.OpenAsync();
        await using (var create = legacy.CreateCommand()) {
            create.CommandText = "CREATE TABLE app_configs(ConfigName TEXT PRIMARY KEY, ConfigValue TEXT)";
            await create.ExecuteNonQueryAsync();
        }
        foreach (JsonProperty config in document.RootElement.EnumerateObject()) {
            await using var insert = legacy.CreateCommand();
            insert.CommandText = "INSERT INTO app_configs(ConfigName,ConfigValue) VALUES($name,$value)";
            insert.Parameters.AddWithValue("$name", config.Name);
            insert.Parameters.AddWithValue("$value", config.Value.GetRawText());
            await insert.ExecuteNonQueryAsync();
        }
    }
}
