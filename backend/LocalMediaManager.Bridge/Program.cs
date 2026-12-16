using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Net.Http.Headers;


if (args.Length > 0 && string.Equals(args[0], "--migration", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await LocalMediaManager.Migration.MigrationCli.RunAsync(args[1..]);
    return;
}

string listenUrl = Environment.GetEnvironmentVariable("LMM_BRIDGE_URL")
    ?? "http://127.0.0.1:47831";
// The bind address may be 0.0.0.0 inside a container. Resource links must use
// the browser-reachable public origin when one is configured.
string bridgeUrl = Environment.GetEnvironmentVariable("LMM_PUBLIC_SERVER_ORIGIN")
    ?? listenUrl;
string nextDataRoot = ResolveDefaultDataRoot();
string databasePath = Environment.GetEnvironmentVariable("LMM_DATABASE_PATH")
    ?? Path.Combine(nextDataRoot, "data", "LocalMediaManager.db");
string installRoot = ResolveInstallRoot(AppContext.BaseDirectory);
string configDatabasePath = Environment.GetEnvironmentVariable("LMM_CONFIG_DATABASE_PATH")
    ?? Path.Combine(nextDataRoot, "config", "app_configs.sqlite");
string? configuredImageRoot = Environment.GetEnvironmentVariable("LMM_IMAGE_ROOT");
string imageRoot = configuredImageRoot
    ?? Path.Combine(nextDataRoot, "MediaStorage");
string? configuredModelRoot = Environment.GetEnvironmentVariable("LMM_MODEL_ROOT");
string? sessionToken = Environment.GetEnvironmentVariable("LMM_BRIDGE_TOKEN");
string? allowedLibraryRoot = Environment.GetEnvironmentVariable("LMM_LIBRARY_ROOTS")
    ?? Environment.GetEnvironmentVariable("LMM_LIBRARY_ROOT");
string? fnosHostDataPath = Environment.GetEnvironmentVariable("LMM_FNOS_DATA_HOST_PATH");
string? fnosMediaHostPaths = Environment.GetEnvironmentVariable("LMM_FNOS_MEDIA_MOUNTS")
    ?? Environment.GetEnvironmentVariable("LMM_FNOS_MEDIA_HOST_PATH");
string? fnosStorageHostPaths = Environment.GetEnvironmentVariable("LMM_FNOS_STORAGE_MOUNTS");
bool standardDockerMode = string.Equals(
    Environment.GetEnvironmentVariable("LMM_DEPLOY_MODE")?.Trim(),
    "docker",
    StringComparison.OrdinalIgnoreCase)
    || (!OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(fnosHostDataPath) && Directory.Exists("/media-roots"));

// A restore plan is intentionally consumed before any hosted service or
// SQLite writer opens the live files. This prevents the UI's planned restore
// from being a no-op and preserves the current database in pre-restore/.
await DataSafetyService.ApplyPendingRestorePlansAsync(databasePath, configDatabasePath);

using var deleteWorkerOwner = await MediaMutationGuard.AdmissionAsync(databasePath + ".server-owner", true, CancellationToken.None);
// Background metadata/image workers can block synchronous file IO. Keep a
// floor of pool threads so foreground requests do not wait seconds for a
// continuation while dozens of bulk tasks are active.
ThreadPool.GetMinThreads(out int minWorkerThreads, out int minIoThreads);
int targetWorkerThreads = Math.Max(minWorkerThreads, Math.Clamp(Environment.ProcessorCount * 4, 32, 96));
int targetIoThreads = Math.Max(minIoThreads, Math.Clamp(Environment.ProcessorCount * 4, 32, 96));
ThreadPool.SetMinThreads(targetWorkerThreads, targetIoThreads);
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(listenUrl);
// Hosting.Diagnostics logs the raw query string before application middleware can
// redact resource tickets. Protected resource requests use explicit, redacted logs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
// Docker health probes and successful API responses otherwise emit several
// framework Info lines per request. Keep application/task logs and warnings.
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Result", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Cors.Infrastructure.CorsService", LogLevel.Warning);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 64L * 1024 * 1024);
builder.Services.AddResponseCompression(options => {
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = [
        "application/json",
        "application/problem+json",
        "text/plain",
        "text/csv",
        "text/css",
        "application/javascript",
        "text/javascript",
        "image/svg+xml",
    ];
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.SetIsOriginAllowed(BridgeRequestSecurity.IsAllowedBrowserOrigin)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .SetPreflightMaxAge(TimeSpan.FromHours(2))));
builder.Services.AddSingleton<ResourceAccessTicketService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ResourceAccessTicketService>());
builder.Services.AddSingleton(new RemoteDeviceAuthService(databasePath));
builder.Services.AddSingleton<IMovieNumberExtractor>(_ => new MovieNumberExtractor(
    Path.Combine(AppContext.BaseDirectory, "movie-number-rules.json")));
builder.Services.AddSingleton(serviceProvider => new MovieNumberManagementService(
    databasePath, serviceProvider.GetRequiredService<IMovieNumberExtractor>()));
builder.Services.AddSingleton(new ProductWriter(databasePath));
builder.Services.AddSingleton(new MovieGroupingWorkflowService(databasePath));
builder.Services.AddSingleton(new TagCatalogService(databasePath));
builder.Services.AddSingleton(serviceProvider => new ActorCatalogService(
    databasePath,
    orphanImageRoot: imageRoot,
    mediaStorageResolver: serviceProvider.GetRequiredService<MediaStoragePathResolver>()));
builder.Services.AddSingleton(new PlaybackSettingsService(databasePath, configDatabasePath));
// No named provider or image clients: every production network path resolves
// the current ProviderNetworkSettings and system proxy through ProviderHttpClients.
builder.Services.AddHttpClient();
builder.Services.AddSingleton(new MetadataAutoSyncFailureService(databasePath));
builder.Services.AddSingleton(serviceProvider => new LibraryWorkflowService(
    databasePath,
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<ImageGenerationTaskService>(),
    allowedLibraryRoot,
    subtitleService: serviceProvider.GetRequiredService<VideoSubtitleService>(),
    onImportedLibraryScanCompleted: (libraryId, ct) =>
        serviceProvider.GetRequiredService<LocalSidecarImportService>().EnqueueAutoImportForLibraryAsync(libraryId, ct),
    metadataSync: serviceProvider.GetRequiredService<MetadataSyncExecutor>(),
    safeDelete: serviceProvider.GetRequiredService<SafeDeleteWorkflowService>(),
    cloudScan: serviceProvider.GetRequiredService<CloudLibraryScanService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<LibraryWorkflowService>());
var mediaStorageResolver = new MediaStoragePathResolver(databasePath, installRoot, configuredImageRoot);
builder.Services.AddSingleton(mediaStorageResolver);
builder.Services.AddSingleton(new MetadataProviderSettingsService(databasePath));
builder.Services.AddSingleton(serviceProvider => new LocalProxyRelayService(
    () => serviceProvider.GetRequiredService<MetadataProviderSettingsService>().ReadNetworkAsync()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<LocalProxyRelayService>());
builder.Services.AddSingleton(new RemoteConnectionStore(databasePath));
builder.Services.AddSingleton(serviceProvider => new RemoteConnectionService(
    databasePath, serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new CloudSubtitleService(
    databasePath,
    serviceProvider.GetRequiredService<RemoteConnectionService>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<ResourceAccessTicketService>()));
builder.Services.AddSingleton(serviceProvider => new RemoteMediaStreamService(
    databasePath,
    serviceProvider.GetRequiredService<RemoteConnectionService>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<ResourceAccessTicketService>(),
    RemoteMediaStreamService.ResolveLoopbackBaseUrl(listenUrl)));
builder.Services.AddSingleton(serviceProvider => new CloudLibraryScanService(
    databasePath,
    serviceProvider.GetRequiredService<RemoteConnectionService>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>()));
builder.Services.AddSingleton(serviceProvider => new MediaProbeService(
    databasePath,
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<RemoteMediaStreamService>()));
builder.Services.AddSingleton(new MetadataWriteService(databasePath));
builder.Services.AddSingleton<MainWriter>();
builder.Services.AddSingleton(serviceProvider => new MetadataBackgroundBufferService(
    databasePath,
    serviceProvider.GetRequiredService<MetadataWriteService>(),
    serviceProvider.GetRequiredService<MainWriter>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<MetadataBackgroundBufferService>());
builder.Services.AddSingleton(serviceProvider => new MetadataHealthAnalysisService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    nextDataRoot));
builder.Services.AddSingleton(serviceProvider => new DashboardSnapshotService(databasePath, bridgeUrl,
    serviceProvider.GetRequiredService<MetadataHealthAnalysisService>(), nextDataRoot));
builder.Services.AddSingleton(sp => new MovieImageImporter(
    databasePath,
    imageRoot));
builder.Services.AddSingleton(new TaskLogService(databasePath));
builder.Services.AddSingleton(new AutomationPlanStore(databasePath));
builder.Services.AddSingleton(new AutomationCleanupStatusStore(nextDataRoot));
builder.Services.AddSingleton(new CustomAutomationPlanService(databasePath));
builder.Services.AddSingleton(new HealthCheckService(databasePath));
builder.Services.AddSingleton(serviceProvider => new AutomationMaintenanceHandler(
    serviceProvider.GetRequiredService<DataSafetyService>(), databasePath,
    serviceProvider.GetRequiredService<AutomationCleanupStatusStore>(), Path.Combine(nextDataRoot, "reports"),
    serviceProvider.GetRequiredService<LogMaintenanceService>(),
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetService<RuntimeLogService>()));
builder.Services.AddSingleton<UnifiedAutomationScheduler>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<UnifiedAutomationScheduler>());
builder.Services.AddSingleton(new FfmpegLocator(databasePath, AppContext.BaseDirectory));
builder.Services.AddSingleton(serviceProvider => new FfmpegPluginSettingsService(
    databasePath, serviceProvider.GetRequiredService<FfmpegLocator>()));
builder.Services.AddSingleton<CompatVideoStreamService>();
builder.Services.AddSingleton<Mp4CttsRepairService>();
builder.Services.AddSingleton(serviceProvider => new AdaptivePlaybackHlsService(
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<Mp4CttsRepairService>()));
builder.Services.AddSingleton(serviceProvider => new SeekPreviewService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<ResourceAccessTicketService>()));
builder.Services.AddSingleton(serviceProvider => new VideoSubtitleService(
    databasePath,
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<ResourceAccessTicketService>(),
    serviceProvider.GetRequiredService<MediaStoragePathResolver>()));
builder.Services.AddSingleton(serviceProvider => new VisualDuplicateService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new ScraperVersionService(
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new FfmpegInstallService(
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(new RenameSettingsService(databasePath));
var aiModels = new AiModelRegistry(configuredModelRoot);
builder.Services.AddSingleton(aiModels);
builder.Services.AddSingleton<AiModelSessionManager>();
builder.Services.AddSingleton<AiInferenceQueue>();
builder.Services.AddSingleton<IPersonDetectionService>(serviceProvider => new OnnxPersonDetectionService(
    aiModels.GetRequiredPath(AiModelRegistry.PersonDetector.Id),
    serviceProvider.GetRequiredService<AiInferenceQueue>()));
builder.Services.AddSingleton(new AiResultCache(nextDataRoot));
builder.Services.AddSingleton<IFaceDetectionService, YuNetFaceDetectionService>();
builder.Services.AddSingleton(serviceProvider => new CoverCropService(
    databasePath,
    serviceProvider.GetRequiredService<IFaceDetectionService>()));
builder.Services.AddSingleton(new CoverResolver(databasePath));
builder.Services.AddSingleton(serviceProvider => new ImageAssetService(databasePath, imageRoot,
    serviceProvider.GetRequiredService<CoverResolver>(), serviceProvider.GetRequiredService<MainWriter>()));
builder.Services.AddSingleton(new GeneratedCoverSettingsService(databasePath));
builder.Services.AddSingleton(serviceProvider => new GeneratedCoverTaskService(databasePath, imageRoot,
    serviceProvider.GetRequiredService<CoverResolver>(), serviceProvider.GetRequiredService<GeneratedCoverSettingsService>(),
    serviceProvider.GetRequiredService<FfmpegLocator>(), serviceProvider.GetRequiredService<TaskLogService>(), serviceProvider.GetRequiredService<IFaceDetectionService>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(), serviceProvider.GetRequiredService<ImageWorkflowService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<GeneratedCoverTaskService>());
builder.Services.AddSingleton(serviceProvider => new ImageWorkflowService(
    databasePath,
    imageRoot,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<ResourceAccessTicketService>()));
builder.Services.AddSingleton(new DataSafetyService(databasePath, configDatabasePath, imageRoot));
builder.Services.AddSingleton(new LogMaintenanceService(Path.Combine(nextDataRoot, "logs")));
builder.Services.AddSingleton(new PerformanceDiagnosticsService(nextDataRoot, databasePath));
builder.Services.AddSingleton(serviceProvider => new SqliteDiagnosticScanService(
    databasePath,
    serviceProvider.GetRequiredService<LibraryWorkflowService>(),
    serviceProvider.GetRequiredService<PerformanceDiagnosticsService>()));
builder.Services.AddSingleton(serviceProvider => new UpdateCheckService(
    serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(),
    databasePath,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new DesktopUpdateInstallerService(
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton<PlatformCommandService>();
builder.Services.AddSingleton(new FnosPathSelectionService(fnosMediaHostPaths, fnosStorageHostPaths, fnosHostDataPath));
builder.Services.AddSingleton(serviceProvider => new AccessLockService(
    databasePath,
    serviceProvider.GetRequiredService<ResourceAccessTicketService>()));
builder.Services.AddSingleton(new DirectWebAccessService(configDatabasePath));
builder.Services.AddSingleton(new OrphanMovieCleanupService(databasePath));
builder.Services.AddSingleton(new FnosScraperDeployService(fnosHostDataPath));
builder.Services.AddSingleton(serviceProvider => new RuntimeLogService(
    nextDataRoot,
    databasePath,
    serviceProvider.GetRequiredService<PerformanceDiagnosticsService>(),
    serviceProvider.GetService<FnosScraperDeployService>(),
    fnosHostDataPath,
    standardDockerMode));
builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(serviceProvider =>
    new RuntimeLogLoggerProvider(serviceProvider.GetRequiredService<RuntimeLogService>()));
builder.Services.AddSingleton(new MediaDirectoryBrowser(fnosMediaHostPaths, standardDockerMode));
builder.Services.AddSingleton(_ => new ImageDownloadService());
builder.Services.AddSingleton(new AiResultCache(nextDataRoot));
builder.Services.AddSingleton(new AiUsageStatsService(nextDataRoot));
builder.Services.AddSingleton(serviceProvider => new AiProviderClient(
    usageStats: serviceProvider.GetRequiredService<AiUsageStatsService>()));
builder.Services.AddSingleton(serviceProvider => new AiMetadataService(
    databasePath,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<AiProviderClient>(),
    serviceProvider.GetRequiredService<AiResultCache>(),
    freeWebClient: serviceProvider.GetRequiredService<FreeWebEnrichClient>(),
    imageDownload: serviceProvider.GetRequiredService<ImageDownloadService>(),
    pathResolver: serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    coverPreviews: serviceProvider.GetRequiredService<CandidateCoverPreviewStore>(),
    usageStats: serviceProvider.GetRequiredService<AiUsageStatsService>()));
builder.Services.AddSingleton(serviceProvider => new NfoService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>()));
builder.Services.AddSingleton<MovieNfoExporter>();
builder.Services.AddSingleton(serviceProvider => new MovieMetadataEditorService(
    databasePath,
    serviceProvider.GetRequiredService<NfoService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<AiMetadataService>()));
builder.Services.AddSingleton(serviceProvider => new AmaneConfigSyncService(
    databasePath,
    null,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new SettingsSaveCoordinator(
    databasePath,
    installRoot,
    configDatabasePath,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<NfoService>(),
    serviceProvider.GetRequiredService<PlaybackSettingsService>(),
    configuredImageRoot,
    serviceProvider.GetRequiredService<AmaneConfigSyncService>()));
builder.Services.AddSingleton<MetadataResourceGates>();
builder.Services.AddSingleton<AdaptiveMetadataScheduler>();
builder.Services.AddSingleton<AdaptiveMetadataConcurrency>();
builder.Services.AddSingleton(_ => new MetaTubeProvider());
builder.Services.AddSingleton(serviceProvider => new AmaneProvider(
    adaptiveConcurrency: serviceProvider.GetRequiredService<AdaptiveMetadataConcurrency>()));
builder.Services.AddSingleton(_ => new JavBusProvider());
builder.Services.AddSingleton(serviceProvider => new ProviderManager(
    new IMetadataProvider[] {
        serviceProvider.GetRequiredService<AmaneProvider>(),
        serviceProvider.GetRequiredService<MetaTubeProvider>(),
        serviceProvider.GetRequiredService<JavBusProvider>(),
    }, serviceProvider.GetRequiredService<IMovieNumberExtractor>()));
builder.Services.AddSingleton<ProviderPlaygroundService>();
builder.Services.AddSingleton(serviceProvider => new MinnanoActorProfileProvider(
    null, serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new WikipediaJpActorProfileProvider(
    null, serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(serviceProvider => new AmaneActorProfileProvider(
    null,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<AdaptiveMetadataConcurrency>()));
builder.Services.AddSingleton(serviceProvider => new MetaTubeActorProfileProvider(
    null, serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddSingleton(new ActorProfileService(databasePath));
builder.Services.AddSingleton(serviceProvider => new ActorProfileProviderService(
    databasePath,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<MinnanoActorProfileProvider>(),
    serviceProvider.GetRequiredService<WikipediaJpActorProfileProvider>(),
    serviceProvider.GetRequiredService<ActorProfileService>(),
    serviceProvider.GetRequiredService<MovieImageImporter>(),
    serviceProvider.GetRequiredService<JavBusProvider>(),
    serviceProvider.GetRequiredService<AmaneActorProfileProvider>(),
    serviceProvider.GetRequiredService<MetaTubeActorProfileProvider>(),
    serviceProvider.GetRequiredService<AiMetadataService>()));
builder.Services.AddSingleton(serviceProvider => new ActorProfileCompleteTaskService(
    databasePath,
    serviceProvider.GetRequiredService<ActorProfileProviderService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ActorProfileCompleteTaskService>());
builder.Services.AddSingleton(serviceProvider => new AiActorDuplicateTaskService(
    databasePath,
    serviceProvider.GetRequiredService<AiMetadataService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<AiActorDuplicateTaskService>());
builder.Services.AddSingleton(serviceProvider => new AiActorRecommendFilterTaskService(
    databasePath,
    serviceProvider.GetRequiredService<AiMetadataService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<AiActorRecommendFilterTaskService>());
builder.Services.AddSingleton(serviceProvider => new AiBatchTranslateTaskService(
    databasePath,
    serviceProvider.GetRequiredService<AiMetadataService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<AiBatchTranslateTaskService>());
builder.Services.AddSingleton(serviceProvider => new ActorMovieRecalibrationTaskService(
    databasePath,
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<IMetadataProvider>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ActorMovieRecalibrationTaskService>());
builder.Services.AddSingleton(serviceProvider => new ActorHealthAuditTaskService(
    databasePath,
    serviceProvider.GetRequiredService<ActorCatalogService>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    bridgeUrl));
builder.Services.AddSingleton(serviceProvider => new ProviderDiagnosticsService(
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<MetaTubeProvider>(),
    serviceProvider.GetRequiredService<JavBusProvider>(),
    serviceProvider.GetRequiredService<AmaneActorProfileProvider>(),
    enableNetworkFiltering: true,
    providerManager: serviceProvider.GetRequiredService<ProviderManager>(),
    amaneMovie: serviceProvider.GetRequiredService<AmaneProvider>(),
    minnanoActors: serviceProvider.GetRequiredService<MinnanoActorProfileProvider>(),
    wikipediaActors: serviceProvider.GetRequiredService<WikipediaJpActorProfileProvider>(),
    ffmpegLocator: serviceProvider.GetRequiredService<FfmpegLocator>(),
    ffmpegSettings: serviceProvider.GetRequiredService<FfmpegPluginSettingsService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ProviderDiagnosticsService>());
builder.Services.AddSingleton<IMetadataProvider>(serviceProvider => new CompositeMetadataProvider(
    serviceProvider.GetRequiredService<ProviderManager>(),
    serviceProvider.GetRequiredService<AmaneProvider>(),
    serviceProvider.GetRequiredService<MetaTubeProvider>(),
    serviceProvider.GetRequiredService<JavBusProvider>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<AdaptiveMetadataConcurrency>(),
    serviceProvider.GetRequiredService<AiMetadataService>()));
builder.Services.AddSingleton<CandidateCoverPreviewStore>();
builder.Services.AddSingleton(serviceProvider => new MetadataSyncExecutor(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    serviceProvider.GetRequiredService<ProviderDiagnosticsService>(),
    serviceProvider.GetRequiredService<IMetadataProvider>(),
    serviceProvider.GetRequiredService<MetadataWriteService>(),
    serviceProvider.GetRequiredService<ImageDownloadService>(),
    serviceProvider.GetRequiredService<NfoService>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<MetadataHealthAnalysisService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<MetadataAutoSyncFailureService>(),
    serviceProvider.GetRequiredService<ImageGenerationTaskService>(),
    buffer: serviceProvider.GetRequiredService<MetadataBackgroundBufferService>(),
    resourceGates: serviceProvider.GetRequiredService<MetadataResourceGates>(),
    scheduler: serviceProvider.GetRequiredService<AdaptiveMetadataScheduler>(),
    imageWorkflow: serviceProvider.GetRequiredService<ImageWorkflowService>(),
    generatedCoverSettings: serviceProvider.GetRequiredService<GeneratedCoverSettingsService>(),
    adaptiveConcurrency: serviceProvider.GetRequiredService<AdaptiveMetadataConcurrency>(),
    actorImageImporter: serviceProvider.GetRequiredService<MovieImageImporter>(),
    coverPreviews: serviceProvider.GetRequiredService<CandidateCoverPreviewStore>(),
    amaneConfigSync: serviceProvider.GetRequiredService<AmaneConfigSyncService>(),
    ffmpegSettings: serviceProvider.GetRequiredService<FfmpegPluginSettingsService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<MetadataSyncExecutor>());
builder.Services.AddSingleton<MetadataSyncAutomationHandler>();
builder.Services.AddSingleton(serviceProvider => new LibraryScanAutomationHandler(
    databasePath, serviceProvider.GetRequiredService<LibraryWorkflowService>()));
builder.Services.AddSingleton(serviceProvider => new ImageCacheTaskService(
    databasePath,
    serviceProvider.GetRequiredService<ImageAssetService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ImageCacheTaskService>());
builder.Services.AddSingleton(serviceProvider => new ImageGenerationTaskService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<ImageWorkflowService>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<FfmpegLocator>(),
    serviceProvider.GetRequiredService<FfmpegPluginSettingsService>(),
    serviceProvider.GetRequiredService<IPersonDetectionService>(),
    serviceProvider.GetService<IFaceDetectionService>(),
    serviceProvider.GetRequiredService<RemoteMediaStreamService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ImageGenerationTaskService>());
builder.Services.AddSingleton(serviceProvider => new FileOrganizerService(
    databasePath,
    serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<AiMetadataService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<FileOrganizerService>());
builder.Services.AddSingleton(serviceProvider => new MetadataRepairWorkflow(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<MetadataHealthAnalysisService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<MetadataRepairWorkflow>());
IPermanentFileDeletion? permanentFiles = PermanentFileDeletion.FromEnvironment()
    ?? (OperatingSystem.IsWindows()
        ? new WindowsPermanentFileDeletion(databasePath, imageRoot, mediaStorageResolver)
        : null);
builder.Services.AddSingleton(serviceProvider => new SafeDeleteWorkflowService(
    databasePath,
    serviceProvider.GetRequiredService<ProductWriter>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    permanentFiles: permanentFiles,
    orphanImageRoot: imageRoot,
    autoCleanupManagedResources: true,
    mediaStorageResolver: serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    onMoviesDeleted: (movieIds, mediaFileIds) => serviceProvider.GetRequiredService<VisualDuplicateService>().NotifyMoviesDeleted(movieIds, mediaFileIds),
    remoteConnections: serviceProvider.GetRequiredService<RemoteConnectionService>(),
    providerSettings: serviceProvider.GetRequiredService<MetadataProviderSettingsService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<SafeDeleteWorkflowService>());
builder.Services.AddSingleton(serviceProvider => new DuplicateOrganizerWorkflowService(
    databasePath,
    serviceProvider.GetRequiredService<SafeDeleteWorkflowService>()));
builder.Services.AddSingleton(serviceProvider => new LocalSidecarImportService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<MetadataWriteService>(),
    serviceProvider.GetRequiredService<MetadataHealthAnalysisService>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<LocalSidecarImportService>());
builder.Services.AddSingleton<FreeWebEnrichClient>();
builder.Services.AddSingleton(serviceProvider => new Crawl4AiWebEnrichService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<MetadataProviderSettingsService>(),
    client: null,
    serviceProvider.GetRequiredService<MetadataWriteService>(),
    serviceProvider.GetRequiredService<ImageDownloadService>(),
    serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<IMovieNumberExtractor>(),
    serviceProvider.GetRequiredService<MetadataHealthAnalysisService>(),
    serviceProvider.GetRequiredService<DashboardSnapshotService>(),
    serviceProvider.GetRequiredService<FreeWebEnrichClient>(),
    serviceProvider.GetRequiredService<AiMetadataService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<Crawl4AiWebEnrichService>());
builder.Services.AddSingleton(serviceProvider => new StorageLayoutMigrationService(
    databasePath,
    serviceProvider.GetRequiredService<MediaStoragePathResolver>(),
    serviceProvider.GetRequiredService<TaskLogService>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<StorageLayoutMigrationService>());
builder.Services.AddSingleton(serviceProvider => new TaskCommandService(databasePath,
    serviceProvider.GetRequiredService<LibraryWorkflowService>(),
    serviceProvider.GetRequiredService<MetadataSyncExecutor>(),
    serviceProvider.GetRequiredService<ImageCacheTaskService>(),
    serviceProvider.GetRequiredService<FileOrganizerService>(),
    serviceProvider.GetRequiredService<ImageGenerationTaskService>(),
    serviceProvider.GetRequiredService<SafeDeleteWorkflowService>(),
    serviceProvider.GetRequiredService<ActorProfileCompleteTaskService>(),
    serviceProvider.GetRequiredService<GeneratedCoverTaskService>(),
    repair: serviceProvider.GetRequiredService<MetadataRepairWorkflow>(),
    logs: serviceProvider.GetRequiredService<TaskLogService>(),
    serviceProvider.GetRequiredService<LocalSidecarImportService>(),
    serviceProvider.GetRequiredService<VisualDuplicateService>(),
    serviceProvider.GetRequiredService<Crawl4AiWebEnrichService>(),
    serviceProvider.GetRequiredService<StorageLayoutMigrationService>(),
    aiActorDuplicates: serviceProvider.GetRequiredService<AiActorDuplicateTaskService>(),
    aiActorRecommendFilter: serviceProvider.GetRequiredService<AiActorRecommendFilterTaskService>(),
    aiBatchTranslate: serviceProvider.GetRequiredService<AiBatchTranslateTaskService>(),
    actorMovieRecalibration: serviceProvider.GetRequiredService<ActorMovieRecalibrationTaskService>()));

var app = builder.Build();
// Register business adapters only after the complete service graph exists. Disabled
// plans remain inert; no scan, sync, backup or cleanup is started during startup.
{
    await app.Services.GetRequiredService<AutomationPlanStore>().EnsureBuiltInPlansAsync();
    if (File.Exists(databasePath)) {
        await FilenameSuffixTagService.ReconcileLegacyMosaicCategoriesAsync(databasePath);
        await app.Services.GetRequiredService<VisualDuplicateService>().RecoverInterruptedTasksAsync();
    }
    UnifiedAutomationScheduler scheduler = app.Services.GetRequiredService<UnifiedAutomationScheduler>();
    scheduler.RegisterBatchHandler("LibraryScan", app.Services.GetRequiredService<LibraryScanAutomationHandler>().HandleBatchAsync);
    scheduler.RegisterBatchHandler("MetadataSync", app.Services.GetRequiredService<MetadataSyncAutomationHandler>().ExecuteBatchAsync);
    AutomationMaintenanceHandler maintenance = app.Services.GetRequiredService<AutomationMaintenanceHandler>();
    scheduler.RegisterHandler("DatabaseBackup", maintenance.BackupAsync);
    scheduler.RegisterHandler("Cleanup", maintenance.CleanupAsync);
    scheduler.RegisterHandler("HealthCheck", app.Services.GetRequiredService<HealthCheckService>().ExecuteScheduledAsync);
    ActorProfileCompleteTaskService actorComplete = app.Services.GetRequiredService<ActorProfileCompleteTaskService>();
    scheduler.RegisterHandler("ActorProfileComplete", async (_, _, token) =>
        (await actorComplete.EnqueueAsync(new ActorProfileCompleteCommand("", 24, AllActors: true), token)).TaskId);
    ActorHealthAuditTaskService actorHealthAudit = app.Services.GetRequiredService<ActorHealthAuditTaskService>();
    scheduler.RegisterHandler("ActorHealthAudit", actorHealthAudit.ExecuteScheduledAsync);
    scheduler.RegisterHandler("SmartAutoTag", async (_, _, token) => {
        await FilenameSuffixTagService.BackfillAllMoviesAsync(databasePath, null, token, background: true);
        return null;
    });
    SafeDeleteWorkflowService safeDelete = app.Services.GetRequiredService<SafeDeleteWorkflowService>();
    scheduler.RegisterHandler("OrphanResourceScan", async (_, _, token) => {
        SafeDeleteLaunchResult scan = await safeDelete.StartOrphanScanAsync(token);
        return scan.TaskId;
    });
    ImageGenerationTaskService imageGeneration = app.Services.GetRequiredService<ImageGenerationTaskService>();
    scheduler.RegisterBatchHandler("MissingScreenshotBackfill", (_, _, token) =>
        imageGeneration.EnqueueMissingScreenshotsBatchAsync(
            ImageGenerationTaskService.DefaultMissingScreenshotBatchLimit, token));
}
PerformanceDiagnosticsRuntime.Service = app.Services.GetRequiredService<PerformanceDiagnosticsService>();
AutoProxyResolver.Shared.OnLocalProxyDetectedAsync = (detectedUrl, ct) =>
    app.Services.GetRequiredService<SettingsSaveCoordinator>().SaveAutoDetectedProxyUrlAsync(detectedUrl, ct);
app.Lifetime.ApplicationStarted.Register(() => {
    // Warm up the dashboard snapshot in the background right after startup so
    // the first Home navigation after a NAS reboot/upgrade paints immediately.
    if (File.Exists(databasePath)) {
        _ = app.Services.GetRequiredService<DashboardSnapshotService>().GetSnapshotAndRefresh(false);
        _ = Task.Run(async () => {
            try {
                MetadataProviderSettingsService metadataSettings = app.Services.GetRequiredService<MetadataProviderSettingsService>();
                int cleanedKeys = await metadataSettings.CleanupLegacyJavinizerSettingsAsync(app.Lifetime.ApplicationStopping);
                if (cleanedKeys > 0)
                    RuntimeLogHub.WriteApp("Info", "Migration", $"已自动清理旧版 Javinizer 配置项（{cleanedKeys} 项）。");
                FnosScraperDeployService fnosDeploy = app.Services.GetRequiredService<FnosScraperDeployService>();
                fnosDeploy.CleanupLegacyJavinizerFiles();
                if (fnosDeploy.IsSupported)
                    _ = await fnosDeploy.GetStatusAsync(requestRefresh: true, app.Lifetime.ApplicationStopping);
                ProviderNetworkSettingsDto currentNet = await metadataSettings.ReadNetworkAsync();
                if (currentNet.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase))
                    await AutoProxyResolver.Shared.ResolveAsync(currentNet, includeImageEnvFallbacks: false, forceRefresh: false, allowAutoSave: true, app.Lifetime.ApplicationStopping);
            } catch { }
        }, CancellationToken.None);
    }
});
bool remoteLanMode = Environment.GetEnvironmentVariable("LMM_REMOTE_LAN_MODE") == "1";
bool desktopTestMode = Environment.GetEnvironmentVariable("LMM_DESKTOP_TEST_MODE") == "1";
JsonSerializerOptions webJsonOptions = new(JsonSerializerDefaults.Web);
app.UseCors();
app.UseResponseCompression();
app.Use(async (context, next) => {
    AutoProxyResolver.Shared.RecordRequestHost(AmaneWebSessionHelper.ResolveRequestHost(context));
    await next();
    if (context.Response.StatusCode == StatusCodes.Status404NotFound
        && !context.Response.HasStarted
        && (context.Request.Path.Value ?? "").StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { code = "API_NOT_FOUND", message = "接口不存在。" });
    }
});
app.Use(async (context, next) => {
    AccessLockService accessLock = context.RequestServices.GetRequiredService<AccessLockService>();
    ResourceAccessTicketService tickets = context.RequestServices.GetRequiredService<ResourceAccessTicketService>();
    string path = context.Request.Path.Value ?? "";
    bool publicLockPath = path.Equals("/health", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/access-lock/status", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/access-lock/unlock", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/access-lock/reset", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/access-lock/lock", StringComparison.OrdinalIgnoreCase);
    bool corsPreflight = HttpMethods.IsOptions(context.Request.Method)
        && context.Request.Headers.ContainsKey("Access-Control-Request-Method");
    string? suppliedTicket = context.Request.Query["ticket"].FirstOrDefault();
    bool validTicketRequest = (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && !string.IsNullOrWhiteSpace(suppliedTicket)
        && tickets.ValidateForRequestPath(suppliedTicket, path);
    bool spaShell = path is "/" or "/index.html"
        || path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
        || (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !Path.HasExtension(path));
    bool frontendBundle = spaShell;
    if (publicLockPath || corsPreflight || validTicketRequest || frontendBundle) {
        await next();
        return;
    }
    if (!accessLock.IsUnlocked(context)) {
        // Cover art and media are also exposed by non-/api paths in some
        // packaging modes; never let those bypass the user unlock state.
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { code = "ACCESS_LOCKED", message = "访问密码锁已开启，请先解锁。" });
        return;
    }
    await next();
});
string? browserWebRoot = Environment.GetEnvironmentVariable("LMM_WEB_ROOT");
if (!string.IsNullOrWhiteSpace(browserWebRoot) && Directory.Exists(browserWebRoot)) {
    var webFiles = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(browserWebRoot));
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = webFiles });
}
app.Use(async (context, next) => {
    // Every interactive API/navigation request is foreground work. Exclude
    // long-lived video Range streams (and static image fetches) so watching a
    // movie or scrolling cached thumbnails does not extend the 750ms quiet window
    // and starve background sync/screenshot/delete workers.
    string path = context.Request.Path.Value ?? string.Empty;
    bool isVideoStream = (path.StartsWith("/api/videos/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/stream/", StringComparison.OrdinalIgnoreCase)))
        || (path.StartsWith("/api/media/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/stream/", StringComparison.OrdinalIgnoreCase)));
    if (isVideoStream) {
        IHttpMinResponseDataRateFeature? minRate = context.Features.Get<IHttpMinResponseDataRateFeature>();
        if (minRate is not null) minRate.MinDataRate = null;
    }
    bool isImageFetch = context.Request.Path.StartsWithSegments("/api/images")
        || context.Request.Path.StartsWithSegments("/api/image-assets")
        || context.Request.Path.StartsWithSegments("/api/covers")
        || (context.Request.Path.StartsWithSegments("/api/actors") && path.EndsWith("/image", StringComparison.OrdinalIgnoreCase));
    bool isBackgroundFriendlyPoll = (HttpMethods.IsGet(context.Request.Method) && (
            context.Request.Path.Equals("/api/tasks", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/api/tasks/page", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/api/actors/ai/suggest-duplicates/latest", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals("/api/actors/maintenance/recalibrate-movies/latest", StringComparison.OrdinalIgnoreCase)
            || (context.Request.Path.StartsWithSegments("/api/tasks") && path.EndsWith("/logs", StringComparison.OrdinalIgnoreCase))
            || context.Request.Path.StartsWithSegments("/api/orphan-resources/tasks")
            || context.Request.Path.Equals("/api/delete/tasks/active", StringComparison.OrdinalIgnoreCase)
            || (context.Request.Path.StartsWithSegments("/api/delete/tasks") && path.EndsWith("/state", StringComparison.OrdinalIgnoreCase))))
        || context.Request.Path.Equals("/api/videos/batch/sync/progress", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals("/api/videos/stream-ticket-state", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals("/api/health-check/run", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals("/api/settings/data-safety/backup", StringComparison.OrdinalIgnoreCase);
    if (context.Request.Path.StartsWithSegments("/health") || isVideoStream || isImageFetch || isBackgroundFriendlyPoll) {
        await next();
        return;
    }
    using IDisposable foreground = SqlitePriority.EnterForeground();
    await next();
});
app.Use(async (context, next) => {
    PerformanceDiagnosticsService diagnostics = context.RequestServices.GetRequiredService<PerformanceDiagnosticsService>();
    if (!diagnostics.Enabled || context.Request.Path.StartsWithSegments("/api/performance-diagnostics/events")) {
        await next();
        return;
    }
    string supplied = context.Request.Headers["X-LMM-Operation-Id"].FirstOrDefault() ?? string.Empty;
    if (context.Request.Path.StartsWithSegments("/api/images") || context.Request.Path.StartsWithSegments("/api/actors") || context.Request.Path.StartsWithSegments("/api/image-assets"))
        supplied = context.Request.Query["lmmRequestId"].FirstOrDefault() ?? supplied;
    string operationId = supplied.Length is > 0 and <= 96 && supplied.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
        ? supplied
        : Guid.NewGuid().ToString("N");
    string? parentOperationId = context.Request.Headers["X-LMM-Parent-Operation-Id"].FirstOrDefault();
    long started = Stopwatch.GetTimestamp();
    string result = "Success";
    using IDisposable operation = diagnostics.PushOperation(operationId, parentOperationId);
    bool imageResponse = context.Request.Path.StartsWithSegments("/api/images") || context.Request.Path.StartsWithSegments("/api/image-assets") || context.Request.Path.StartsWithSegments("/api/actors");
    if (imageResponse)
        context.Response.OnCompleted(() => {
            diagnostics.Record("Image", "Response", "IMAGE_RESPONSE_COMPLETE", Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                context.RequestAborted.IsCancellationRequested ? "Cancelled" : "Success", null,
                new Dictionary<string, object?> {
                    ["requestId"] = operationId,
                    ["statusCode"] = context.Response.StatusCode,
                    ["responseBytes"] = context.Response.ContentLength,
                    ["transportBoundary"] = "response-on-completed",
                });
            return Task.CompletedTask;
        });
    diagnostics.Record("Api", context.Request.Path.Value ?? "/", "API_START", 0, "Started", null,
        new Dictionary<string, object?> { ["requestId"] = operationId, ["bridgeProcessingStartedUtc"] = DateTimeOffset.UtcNow.ToString("O"), ["gatewayNetworkVisibility"] = "Unknown", ["receiveBoundary"] = "BridgeDiagnosticMiddleware" });
    try { await next(); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { result = "Cancelled"; }
    catch { result = "Error"; throw; }
    finally {
        diagnostics.Record("Api", context.Request.Path.Value ?? "/", "API_TOTAL",
            Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            result == "Success" && context.Response.StatusCode >= 400 ? "Error" : result,
            null,
            new Dictionary<string, object?> {
                ["requestId"] = operationId,
                ["method"] = context.Request.Method,
                ["statusCode"] = context.Response.StatusCode,
                ["responseBytes"] = context.Response.ContentLength,
                ["route"] = context.Request.Path.Value,
            });
    }
});
app.Use(async (context, next) => {
    try {
        if (context.GetEndpoint() is null
            && (context.Request.Path.Value ?? "").StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new { code = "API_NOT_FOUND", message = "接口不存在。" });
            return;
        }
        string path = context.Request.Path.Value ?? string.Empty;
        ResourceAccessTicketService ticketService = context.RequestServices.GetRequiredService<ResourceAccessTicketService>();
        string? resourceTicket = context.Request.Query["ticket"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(resourceTicket)) {
            context.Items["LMM.ResourceTicket"] = resourceTicket;
            context.Request.QueryString = context.Request.Query.Count <= 1
                ? QueryString.Empty
                : new QueryString("?" + string.Join("&", context.Request.Query
                    .Where(item => !item.Key.Equals("ticket", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(item => item.Value.Select(value => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(value ?? string.Empty)}"))));
        }
        bool ticketAccess = !string.IsNullOrWhiteSpace(resourceTicket)
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && ticketService.ValidateForRequestPath(resourceTicket, path);
        context.Items["LMM.ValidResourceTicket"] = ticketAccess;
        bool remotePublic = BridgeRequestSecurity.IsRemoteAuthPublicPath(context.Request.Method, path);
        bool remoteManagement = BridgeRequestSecurity.IsRemoteAuthManagementPath(path);
        bool lanAccess = BridgeRequestSecurity.IsLanModeRequest(context);
        bool validInternalSession = !string.IsNullOrWhiteSpace(sessionToken)
            && context.Request.Headers.TryGetValue("X-LMM-Session", out var suppliedSession)
            && suppliedSession == sessionToken;
        if (validInternalSession || lanAccess) {
            context.Items["LMM.HasSessionAuth"] = true;
        }
        if (remoteLanMode
            && path.StartsWith("/api/remote-auth/", StringComparison.OrdinalIgnoreCase)) {
            context.Response.StatusCode = StatusCodes.Status410Gone;
            await context.Response.WriteAsJsonAsync(new { code = "REMOTE_PAIRING_REMOVED", message = "局域网模式不使用设备配对或刷新令牌。" });
            return;
        }
        if (BridgeRequestSecurity.RequiresSession(context.Request.Method, path) && !ticketAccess && !lanAccess) {
            if (remoteManagement) {
                if (!validInternalSession) {
                    context.Response.StatusCode = string.IsNullOrWhiteSpace(sessionToken) ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { code = string.IsNullOrWhiteSpace(sessionToken) ? "SESSION_UNAVAILABLE" : "INVALID_SESSION", message = "仅受信任的 fnOS/桌面会话可管理 Remote 设备。" });
                    return;
                }
            } else if (!validInternalSession) {
                if (remoteLanMode) {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { code = "LAN_EDGE_REQUIRED", message = "请通过局域网 Remote Edge 访问 Bridge。" });
                    return;
                }
                string? bearer = context.Request.Headers.Authorization.ToString();
                if (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    bearer = bearer[7..].Trim();
                else
                    bearer = null;
                RemoteDeviceAuthService auth = context.RequestServices.GetRequiredService<RemoteDeviceAuthService>();
                long authStarted = Stopwatch.GetTimestamp();
                RemoteDevicePrincipal? principal = await auth.ValidateAccessTokenAsync(bearer, context.RequestAborted);
                if (PerformanceDiagnosticsRuntime.Service?.Enabled == true)
                    PerformanceDiagnosticsRuntime.Service.Record("RemoteAuth", "AccessToken", "ACCESS_TOKEN_VALIDATE",
                        Stopwatch.GetElapsedTime(authStarted).TotalMilliseconds,
                        principal is null ? "Rejected" : "Success", null,
                        new Dictionary<string, object?> { ["route"] = path, ["touchPolicy"] = "throttled-30s-background" });
                if (principal is null) {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { code = "INVALID_SESSION", message = "Bridge 会话或 Remote 设备凭据无效。" });
                    return;
                }
                context.Items["LMM.RemoteDevice"] = principal;
                context.Items["LMM.HasSessionAuth"] = true;
            }
        }
        bool playbackStream = context.Request.Path.Value?.Contains("/api/videos/", StringComparison.OrdinalIgnoreCase) == true
            && (context.Request.Path.Value.EndsWith("/stream", StringComparison.OrdinalIgnoreCase)
                || (context.Request.Path.Value.Contains("/stream/", StringComparison.OrdinalIgnoreCase)
                    && !context.Request.Path.Value.Contains("/stream/hls/", StringComparison.OrdinalIgnoreCase)));
        if (playbackStream && desktopTestMode) {
            string videoId = context.Request.RouteValues.TryGetValue("dataId", out var routeId) ? routeId?.ToString() ?? "?" : context.Request.Path.Value ?? "?";
            Console.WriteLine($"PlaybackStreamRequest time={DateTimeOffset.UtcNow:O} video={videoId} range={context.Request.Headers.Range.ToString() ?? "none"}");
        }
        await next();
        if (playbackStream && desktopTestMode)
            Console.WriteLine($"PlaybackStreamResponse status={context.Response.StatusCode}");
    } catch (KeyNotFoundException error) {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { code = "NOT_FOUND", message = error.Message });
    } catch (UnauthorizedAccessException error) {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code = "CONFIRMATION_REQUIRED", message = error.Message });
    } catch (MediaDeletionConflictException error) {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code = "DELETE_IN_PROGRESS", message = error.Message });
    } catch (SqliteException error) when (error.SqliteErrorCode == 19 &&
        (error.Message.Contains("Resource protected by unfinished DeleteMedia task", StringComparison.Ordinal) ||
         error.Message.Contains("Unfinished deletion:", StringComparison.Ordinal) || error.Message.Contains("Latest orphan resource snapshot", StringComparison.Ordinal))) {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code = "DELETE_IN_PROGRESS", message = "存在未完成的删除任务，请继续或重试原任务；恢复依据不会被清理。" });
    } catch (PlatformNotSupportedException error) {
        context.Response.StatusCode = StatusCodes.Status501NotImplemented;
        await context.Response.WriteAsJsonAsync(new { code = "PLATFORM_NOT_SUPPORTED", message = error.Message });
    } catch (ArgumentException error) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { code = "INVALID_INPUT", message = CleanArgumentMessage(error) });
    } catch (InvalidDataException error) {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { code = "INVALID_IMAGE", message = error.Message });
    } catch (InvalidOperationException error) {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code = "CONFLICT", message = error.Message });
    } catch (RemoteAuthException error) {
        context.Response.StatusCode = error.StatusCode;
        await context.Response.WriteAsJsonAsync(new { code = error.Code, message = error.Message });
    } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
        // Let the outer performance middleware classify client disconnects as
        // Cancelled. Do not turn a request abort into the generic 500 path.
        // A response may already have started, so only set a diagnostic status
        // while it is still safe to do so; the exception is rethrown either way.
        if (!context.Response.HasStarted)
            context.Response.StatusCode = 499;
        throw;
    } catch (Exception error) {
        string requestId = PerformanceDiagnosticsRuntime.OperationId.Value ?? "unknown";
        string stage = error is SqliteException ? "SQLite" :
            context.Request.Path.Value?.Contains("/image", StringComparison.OrdinalIgnoreCase) == true ? "Image" : "Request";
        string message = error.Message.Replace(databasePath, "<database>", StringComparison.OrdinalIgnoreCase);
        PerformanceDiagnosticsRuntime.Service?.Record("Api", context.Request.Path.Value ?? "/", "API_EXCEPTION",
            0, "Error", null, new Dictionary<string, object?> {
                ["requestId"] = requestId,
                ["route"] = context.Request.Path.Value,
                ["method"] = context.Request.Method,
                ["statusCode"] = StatusCodes.Status500InternalServerError,
                ["stage"] = stage,
                ["exceptionType"] = error.GetType().FullName,
                ["message"] = message.Length > 512 ? message[..512] : message,
                ["stackTrace"] = error.StackTrace is { Length: > 0 } stack
                    ? (stack.Length > 4000 ? stack[..4000] : stack) : null,
            });
        Console.Error.WriteLine(error);
        RuntimeLogHub.WriteApp("ERROR", "ApiException",
            $"{context.Request.Method} {context.Request.Path.Value} -> {error.GetType().Name}: {message}");
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        string clientMessage = error is SqliteException
            ? $"数据库操作失败：{message}"
            : $"操作失败：{message}";
        await context.Response.WriteAsJsonAsync(new { code = "INTERNAL_ERROR", message = clientMessage });
    }
});

app.MapGet("/api/access-lock/status", (HttpContext context, AccessLockService service) =>
    Results.Ok(service.Status(context)));
app.MapPost("/api/access-lock/unlock", (AccessLockUnlockCommand command, HttpContext context, AccessLockService service) => {
    AccessLockResultDto result = service.Unlock(command, context);
    return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: result.RetryAfterSeconds > 0 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized);
});
app.MapPost("/api/access-lock/configure", (AccessLockCommand command, HttpContext context, AccessLockService service) => {
    AccessLockResultDto result = service.Configure(command, context);
    return result.Success
        ? Results.Ok(result)
        : Results.Json(result, statusCode: result.RetryAfterSeconds > 0 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status400BadRequest);
});
app.MapPost("/api/access-lock/disable", (AccessLockDisableCommand command, HttpContext context, AccessLockService service) => {
    AccessLockResultDto result = service.Disable(command.CurrentPassword, context);
    return result.Success
        ? Results.Ok(result)
        : Results.Json(result, statusCode: result.RetryAfterSeconds > 0 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized);
});
app.MapPost("/api/access-lock/reset", (AccessLockResetCommand command, HttpContext context, AccessLockService service) => {
    AccessLockResultDto result = service.Reset(command, context);
    return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: result.RetryAfterSeconds > 0 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized);
});
app.MapPost("/api/access-lock/lock", (HttpContext context, AccessLockService service) => Results.Ok(service.Lock(context)));
app.MapGet("/api/settings/direct-web", (DirectWebAccessService service) => Results.Ok(service.Status()));
app.MapPut("/api/settings/direct-web", (DirectWebAccessUpdateCommand command, DirectWebAccessService service) =>
    Results.Ok(service.SetEnabled(command.Enabled)));
string? devBuildTag = Environment.GetEnvironmentVariable("LMM_DEV_BUILD_TAG")?.Trim();
if (string.IsNullOrWhiteSpace(devBuildTag)) devBuildTag = null;
app.MapGet("/health", () => Results.Ok(new {
    product = "Local Media Manager",
    abbreviation = "LMM",
    version = ProductVersion.Current,
    devTag = devBuildTag,
    status = "ok",
    databaseAvailable = File.Exists(databasePath),
    configDatabaseAvailable = File.Exists(configDatabasePath),
    readOnly = false,
    writeEnabled = !string.IsNullOrWhiteSpace(sessionToken),
    sessionAuthentication = "X-LMM-Session",
    dataSeparated = true,
    legacyDatabaseUsedForRuntime = false,
}));

app.MapPost("/api/remote-auth/pairing-requests", async (RemotePairingCreateCommand command, RemoteDeviceAuthService auth, CancellationToken token) =>
    Results.Ok(await auth.CreatePairingRequestAsync(command.DeviceName, token)));
app.MapGet("/api/remote-auth/pairing-requests", async (int? limit, RemoteDeviceAuthService auth, CancellationToken token) => Results.Ok(await auth.GetPairingHistoryAsync(limit ?? 50, token)));
app.MapGet("/api/remote-auth/pairing-requests/pending", async (RemoteDeviceAuthService auth, CancellationToken token) => Results.Ok(await auth.GetPendingPairingsAsync(token)));
app.MapPost("/api/remote-auth/pairing-requests/{pairingId}/approve", async (string pairingId, RemoteDeviceAuthService auth, CancellationToken token) => { await auth.ApprovePairingAsync(pairingId, true, token); return Results.Ok(); });
app.MapPost("/api/remote-auth/pairing-requests/{pairingId}/reject", async (string pairingId, RemoteDeviceAuthService auth, CancellationToken token) => { await auth.ApprovePairingAsync(pairingId, false, token); return Results.Ok(); });
app.MapPost("/api/remote-auth/pairing-requests/{pairingId}/complete", async (string pairingId, RemotePairingCompleteCommand command, RemoteDeviceAuthService auth, CancellationToken token) => Results.Ok(await auth.CompletePairingAsync(pairingId, command.DeviceCode, token)));
app.MapPost("/api/remote-auth/token/refresh", async (RemoteRefreshCommand command, RemoteDeviceAuthService auth, CancellationToken token) => Results.Ok(await auth.RefreshAsync(command.RefreshToken, token)));
app.MapGet("/api/remote-auth/devices", async (RemoteDeviceAuthService auth, CancellationToken token) => Results.Ok(await auth.ListDevicesAsync(token)));
app.MapPost("/api/remote-auth/devices/{deviceId}/revoke", async (string deviceId, RemoteDeviceAuthService auth, CancellationToken token) => { await auth.RevokeDeviceAsync(deviceId, token); return Results.Ok(); });

app.MapGet("/api/server-info", () => Results.Ok(new ServerInfoDto(
    "Local Media Manager", ProductVersion.Current, "v1", RuntimeInformation.OSDescription, 21,
    new Dictionary<string, bool> {
        ["scan"] = true, ["metadata"] = true, ["ffmpeg"] = true, ["ai"] = true, ["image"] = true, ["stream"] = true,
        ["recycleBin"] = OperatingSystem.IsWindows(), ["permanentDelete"] = permanentFiles is not null,
    })));

app.MapGet("/api/runtime/storage", () => Results.Ok(
    RuntimeStorageInfo.FromEnvironment(nextDataRoot, imageRoot, fnosHostDataPath, standardDockerMode)));
app.MapGet("/api/platform/fnos/media-folder", async (string path, FnosPathSelectionService service, CancellationToken token) =>
    Results.Ok(await service.DescribeServerPathAsync(path, token)));
app.MapGet("/api/platform/fnos/path-mappings", async (FnosPathSelectionService service, CancellationToken token) =>
    Results.Ok(await service.GetPathDisplayMappingsAsync(token)));
app.MapGet("/api/media-directories", (string? path, MediaDirectoryBrowser browser) =>
{
    try
    {
        var listing = browser.List(path);
        return listing.Available ? Results.Ok(listing) : Results.NotFound(listing);
    }
    catch (ArgumentException error)
    {
        return Results.BadRequest(new { message = CleanArgumentMessage(error) });
    }
});
app.MapPost("/api/platform/fnos/media-folder/resolve", async (FnosMediaPathCommand command, FnosPathSelectionService service, CancellationToken token) =>
    Results.Ok(await service.ResolveSelectedHostPathAsync(command.Path, token)));
app.MapGet("/api/platform/fnos/scrapers/status", async (bool? refresh, HttpContext context, FnosScraperDeployService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    return Results.Ok(await service.GetStatusAsync(refresh == true, token));
});
app.MapPost("/api/platform/fnos/scrapers/action", async (FnosScraperDeployCommand command, HttpContext context, FnosScraperDeployService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    return Results.Ok(await service.EnqueueActionAsync(command, token));
});
app.MapGet("/api/platform/fnos/scrapers/logs", async (string? service, int? tail, HttpContext context, FnosScraperDeployService deployService, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    return Results.Ok(await deployService.GetLogsAsync(service, tail ?? 50, token));
});
app.MapGet("/api/fnos/scraper/logs", async (string? service, int? tail, HttpContext context, FnosScraperDeployService deployService, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    return Results.Ok(await deployService.GetLogsAsync(service, tail ?? 50, token));
});
app.MapPost("/api/platform/fnos/scrapers/sync-settings", async (HttpContext context, FnosScraperDeployService deployService, SettingsSaveCoordinator settings, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    FnosScraperDeployStatusDto status = await deployService.GetStatusAsync(false, token);
    if (!status.Supported) return Results.BadRequest(new { message = "当前不是由 fnOS 管理的 NAS 运行环境。" });
    string amaneToken = await deployService.ReadAmaneTokenForSyncAsync(token);
    UnifiedSettingsDto current = await settings.ReadAsync(token);
    AmaneSettingsDto amane = current.Amane ?? SettingsDefaults.Amane;
    MetaTubeSettingsDto metaTube = current.MetaTube;
    if (status.AmaneRunning && !string.IsNullOrWhiteSpace(status.AmaneUrl))
        amane = amane with { Enabled = true, BaseUrl = status.AmaneUrl, ApiToken = string.IsNullOrWhiteSpace(amaneToken) ? amane.ApiToken : amaneToken };
    if (status.MetaTubeRunning && !string.IsNullOrWhiteSpace(status.MetaTubeUrl))
        metaTube = metaTube with { Enabled = true, BaseUrl = status.MetaTubeUrl };
    UnifiedSettingsSaveResult saved = await settings.SaveAsync(current with { Amane = amane, MetaTube = metaTube }, false, token);
    string syncMessage = string.IsNullOrWhiteSpace(saved.Message) ? "NAS 同步服务地址与 Token 已由服务端读取并写入软件设置。" : saved.Message;
    return Results.Ok(new FnosScraperSettingsSyncResultDto(
        true,
        syncMessage,
        status.AmaneUrl,
        status.MetaTubeUrl,
        status.AmaneTokenReady));
});

app.MapGet("/api/settings", async (MetadataProviderSettingsService settings) =>
    Results.Ok(await SettingsReader.ReadAsync(configDatabasePath, await settings.ReadMetaTubeAsync())));
app.MapGet("/api/settings/all", async (SettingsSaveCoordinator coordinator, CancellationToken token) =>
    Results.Ok(await coordinator.ReadAsync(token)));
app.MapGet("/api/settings/defaults", (SettingsSaveCoordinator coordinator) =>
    Results.Ok(coordinator.DefaultSettings()));
app.MapGet("/api/performance-diagnostics/status", (PerformanceDiagnosticsService diagnostics) => Results.Ok(diagnostics.Status()));
app.MapPost("/api/performance-diagnostics/start", async (PerformanceSessionStartCommand command, PerformanceDiagnosticsService diagnostics, CancellationToken token) =>
    Results.Ok(await diagnostics.StartAsync(command, token)));
app.MapPost("/api/performance-diagnostics/stop", (PerformanceDiagnosticsService diagnostics) => Results.Ok(diagnostics.Stop()));
app.MapPost("/api/performance-diagnostics/summary", (PerformanceDiagnosticsService diagnostics) => Results.Ok(diagnostics.GenerateSummary()));
app.MapPost("/api/performance-diagnostics/events", (PerformanceEventCommand[] events, PerformanceDiagnosticsService diagnostics) => {
    foreach (PerformanceEventCommand item in events.Take(500)) diagnostics.Record(item);
    return Results.Ok(diagnostics.Status());
});
app.MapGet("/api/performance-diagnostics/export", (bool? hideMediaFileNames, PerformanceDiagnosticsService diagnostics) => {
    PerformanceExportResult export = diagnostics.CreateExport(hideMediaFileNames != false);
    return Results.File(export.Path, "application/zip", export.FileName);
});
app.MapPost("/api/performance-diagnostics/open-directory", (PerformanceDiagnosticsService diagnostics, PlatformCommandService platform) =>
    Results.Ok(platform.OpenDirectory(diagnostics.Status().LogDirectory)));
app.MapPost("/api/performance-diagnostics/cleanup", (PerformanceDiagnosticsService diagnostics) =>
    Results.Ok(new { deletedSessions = diagnostics.ClearOldSessions(), diagnostics.Status().LogDirectory }));
app.MapGet("/api/runtime-logs/status", (RuntimeLogService logs) => Results.Ok(logs.Status()));
app.MapPost("/api/runtime-logs/mode", async (RuntimeLogModeCommand command, RuntimeLogService logs, CancellationToken token) =>
    Results.Ok(await logs.SetModeAsync(command.Mode, token)));
app.MapPost("/api/runtime-logs/export", async (RuntimeLogExportCommand command, RuntimeLogService logs, CancellationToken token) => {
    RuntimeLogExportResult export = await logs.CreateExportAsync(command, token);
    return Results.File(export.Path, "application/zip", export.FileName);
});
app.MapPost("/api/runtime-logs/cleanup", (RuntimeLogService logs) => Results.Ok(logs.CleanupOldLogs()));
app.MapPost("/api/runtime-logs/open-directory", (RuntimeLogService logs, PlatformCommandService platform) =>
    Results.Ok(platform.OpenDirectory(logs.LogDirectory)));
app.MapGet("/api/sqlite-diagnostic-scan/status", (SqliteDiagnosticScanService service) => Results.Ok(service.Status()));
app.MapPost("/api/libraries/{libraryId:long}/diagnostic-scan", async (long libraryId, SqliteDiagnosticScanService service, CancellationToken token) =>
    Results.Ok(await service.StartAsync(libraryId, token)));
app.MapGet("/api/sqlite-diagnostic-scan/export", (bool? hideMediaFileNames, SqliteDiagnosticScanService service, PerformanceDiagnosticsService diagnostics) => {
    DiagnosticScanStatus status = service.Status();
    if (status.SessionId is null || status.State is "Starting" or "Running") return Results.BadRequest(new { message = "诊断扫描尚未结束。" });
    PerformanceExportResult export = diagnostics.CreateExport(hideMediaFileNames != false);
    return Results.File(export.Path, "application/zip", export.FileName);
});
app.MapPut("/api/settings/all", async (UnifiedSettingsDto input, bool? createMissingMediaStorageRoot,
    SettingsSaveCoordinator coordinator, MetadataHealthAnalysisService healthService, DashboardSnapshotService dashboards, CancellationToken token) => {
    UnifiedSettingsSaveResult result = await coordinator.SaveAsync(input, createMissingMediaStorageRoot == true, token);
    if (result.ChangedFields.Contains("metadataHealth", StringComparer.Ordinal)) {
        healthService.Invalidate();
        dashboards.Invalidate();
    }
    return Results.Ok(result);
});
app.MapPut("/api/settings/metadata-health/rules", async (MetadataHealthSettingsDto input,
    SettingsSaveCoordinator coordinator, MetadataHealthAnalysisService healthService, DashboardSnapshotService dashboards, CancellationToken token) => {
    MetadataHealthSettingsDto saved = await coordinator.SaveMetadataHealthRulesAsync(input.EnabledFields, token);
    healthService.Invalidate();
    dashboards.Invalidate();
    return Results.Ok(saved);
});
app.MapGet("/api/settings/network/auto-status", async (HttpContext httpContext, bool? refresh, MetadataProviderSettingsService settingsService, CancellationToken token) => {
    AutoProxyResolver.Shared.RecordRequestHost(AmaneWebSessionHelper.ResolveRequestHost(httpContext));
    ProviderNetworkSettingsDto current = await settingsService.ReadNetworkAsync();
    AutoProxyResolution resolved = await AutoProxyResolver.Shared.ResolveAsync(
        current,
        includeImageEnvFallbacks: false,
        forceRefresh: refresh == true,
        allowAutoSave: true,
        token);
    return Results.Ok(resolved.Status);
});
app.MapPost("/api/settings/network/auto-detect", async (HttpContext httpContext, AutoNetworkDetectCommand? command, MetadataProviderSettingsService settingsService, CancellationToken token) => {
    AutoProxyResolver.Shared.RecordRequestHost(AmaneWebSessionHelper.ResolveRequestHost(httpContext));
    ProviderNetworkSettingsDto target = command?.Network is not null
        ? MetadataProviderSettingsService.NormalizeNetwork(command.Network)
        : await settingsService.ReadNetworkAsync();
    AutoProxyResolution resolved = await AutoProxyResolver.Shared.ResolveAsync(
        target,
        includeImageEnvFallbacks: false,
        forceRefresh: command?.ForceRefresh ?? true,
        allowAutoSave: command?.AutoSave ?? true,
        token);
    return Results.Ok(resolved.Status);
});
app.MapPut("/api/settings/providers/metatube", async (MetaTubeSettingsDto input, MetadataProviderSettingsService settings) =>
    Results.Ok(await settings.SaveMetaTubeAsync(input)));
app.MapPost("/api/settings/providers/amane/test", async (AmaneSettingsDto input, AmaneProvider provider,
    MetadataProviderSettingsService settingsService, ProviderDiagnosticsService diagnostics, CancellationToken token) => {
    ProviderConnectionResult result = await provider.TestConnectionAsync(new(await settingsService.ReadMetaTubeAsync(),
        await settingsService.ReadJavBusAsync(), Network: await settingsService.ReadNetworkAsync()) {
        Amane = MetadataProviderSettingsService.NormalizeAmane(input),
        DiagnosticDryRun = true,
    }, token);
    if (result.Success) diagnostics.RecordManualTestSuccess("Amane");
    return Results.Ok(result);
});
app.MapGet("/api/settings/providers/ai/status", async (AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.GetStatusAsync(token)));
app.MapPost("/api/settings/providers/ai/test", async (AiProviderSettingsDto input, AiMetadataService ai, MetadataProviderSettingsService settingsService, CancellationToken token) =>
    Results.Ok(await ai.TestConnectionAsync(input, await settingsService.ReadNetworkAsync(), token)));
app.MapPost("/api/settings/providers/ai/models", async (AiProviderSettingsDto input, AiMetadataService ai, MetadataProviderSettingsService settingsService, CancellationToken token) =>
    Results.Ok(await ai.ListModelsAsync(input, await settingsService.ReadNetworkAsync(), token)));
app.MapGet("/api/ai/usage-stats", (AiUsageStatsService stats) =>
    Results.Ok(stats.GetSnapshot()));
app.MapPost("/api/ai/usage-stats/reset", (AiUsageStatsService stats) => {
    stats.Reset();
    return Results.Ok(stats.GetSnapshot());
});
app.MapGet("/api/ai/translate/candidates", async (long? libraryId, string? query, int? limit, int? offset, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.ListUntranslatedMoviesAsync(libraryId, query, limit ?? 50, offset ?? 0, token)));
app.MapGet("/api/ai/translate/actor-candidates", async (string? query, int? limit, int? offset, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.ListUntranslatedActorsAsync(query, limit ?? 100, offset ?? 0, token)));
app.MapPost("/api/ai/translate/batch", async (AiBatchTranslateCommand command, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.TranslateMoviesBatchAsync(command, token)));
app.MapPost("/api/ai/translate/batch/start", async (AiBatchTranslateTaskStartCommand command, AiBatchTranslateTaskService service, CancellationToken token) =>
    Results.Ok(await service.StartAsync(command, token)));
app.MapGet("/api/ai/translate/batch/latest", async (AiBatchTranslateTaskService service, CancellationToken token) =>
    Results.Ok(await service.GetLatestResultAsync(token)));
app.MapPost("/api/videos/{movieId:long}/ai/translate", async (long movieId, AiMovieTranslateCommand? command, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.TranslateMovieAsync(movieId, command ?? new AiMovieTranslateCommand(), token)));
app.MapPost("/api/videos/{movieId:long}/ai/enrich-preview", async (long movieId, bool? force, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.PreviewMovieEnrichAsync(movieId, force == true, token)));
app.MapPost("/api/videos/{movieId:long}/ai/enrich-apply", async (long movieId, AiMovieEnrichApplyCommand command, AiMetadataService ai, MovieMetadataEditorService editor, FileOrganizerService organizer, CancellationToken token) =>
    Results.Ok(await ai.ApplyMovieEnrichAsync(movieId, command, editor, organizer, token)));
app.MapPost("/api/videos/{movieId:long}/ai/vision-lookup", async (long movieId, AiVisionLookupCommand command, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.LookupCodeByVisionAsync(movieId, command.ImageIds ?? [], token)));
app.MapPost("/api/settings/providers/metatube/test", async (MetaTubeSettingsDto input, MetaTubeProvider provider,
    MetadataProviderSettingsService settingsService, ProviderDiagnosticsService diagnostics, CancellationToken token) => {
    ProviderConnectionResult result = await provider.TestConnectionAsync(new(input with {
        BaseUrl = input.BaseUrl.Trim().TrimEnd('/') + "/",
    }, await settingsService.ReadJavBusAsync(), Network: await settingsService.ReadNetworkAsync()) {
        DiagnosticDryRun = true,
    }, token);
    if (result.Success) diagnostics.RecordManualTestSuccess("MetaTube");
    return Results.Ok(result);
});
app.MapPost("/api/settings/providers/javbus/test", async (JavBusSettingsDto input, JavBusProvider provider,
    MetadataProviderSettingsService settingsService, ProviderDiagnosticsService diagnostics, CancellationToken token) => {
    ProviderConnectionResult result = await provider.TestConnectionAsync(new(await settingsService.ReadMetaTubeAsync(),
        MetadataProviderSettingsService.NormalizeJavBus(input), Network: await settingsService.ReadNetworkAsync()) {
        DiagnosticDryRun = true,
    }, token);
    if (result.Success) {
        provider.ClearDomainHealth();
        diagnostics.RecordManualTestSuccess("JavBus");
    }
    return Results.Ok(result);
});
app.MapPost("/api/settings/providers/javbus/test-url", async (JavBusUrlTestCommand command, JavBusProvider provider,
    MetadataProviderSettingsService settingsService, ProviderDiagnosticsService diagnostics, CancellationToken token) => {
    ProviderConnectionResult result = await provider.TestSingleUrlAsync(command, command.Network ?? await settingsService.ReadNetworkAsync(), token);
    if (result.Success) {
        provider.ClearDomainHealth();
        diagnostics.RecordManualTestSuccess("JavBus");
    }
    return Results.Ok(result);
});
app.MapPost("/api/settings/providers/javbus/test-mirrors", async (JavBusMirrorBatchTestCommand command, JavBusProvider provider,
    MetadataProviderSettingsService settingsService, ProviderDiagnosticsService diagnostics, CancellationToken token) => {
    JavBusMirrorBatchTestResult result = await provider.TestAllMirrorsAsync(command,
        command.Network ?? await settingsService.ReadNetworkAsync(), token);
    if (result.Items.Any(item => item.Reachable)) {
        provider.ClearDomainHealth();
        diagnostics.RecordManualTestSuccess("JavBus");
    }
    return Results.Ok(result);
});
app.MapGet("/api/settings/providers/javbus/health", async (JavBusProvider provider, MetadataProviderSettingsService settingsService) =>
    Results.Ok(provider.GetDomainHealthSnapshot(await settingsService.ReadJavBusAsync())));
app.MapGet("/api/settings/providers/versions", async (bool? force, ScraperVersionService versions, CancellationToken token) =>
    Results.Ok(await versions.GetOverviewAsync(force == true, token)));
app.MapPost("/api/settings/providers/amane/web-session", async (AmaneWebSessionCommand? command, HttpContext context, MetadataProviderSettingsService settingsService) =>
    await AmaneWebSessionHelper.PrepareAsync(command, context, settingsService));
app.MapGet("/api/settings/providers/amane/cookie-status", async (MetadataProviderSettingsService settingsService, AmaneConfigSyncService configSync, CancellationToken token) =>
    Results.Ok(await configSync.ReadRemoteCookieStatusAsync(await settingsService.ReadAmaneAsync(), await settingsService.ReadNetworkAsync(), token)));
app.MapPost("/api/settings/providers/amane/sync-cookies", async (MetadataProviderSettingsService settingsService, AmaneConfigSyncService configSync, CancellationToken token) =>
    Results.Ok(await configSync.SyncSiteCookiesAsync(await settingsService.ReadAmaneAsync(), await settingsService.ReadNetworkAsync(), AmaneConfigSyncService.SupportedSiteKeys, token)));
app.MapPost("/api/settings/providers/amane/test-cookies", async (AmaneCookieTestCommand? command, MetadataProviderSettingsService settingsService, AmaneConfigSyncService configSync, CancellationToken token) =>
    Results.Ok(await configSync.TestSiteCookiesAsync(await settingsService.ReadAmaneAsync(), await settingsService.ReadNetworkAsync(), command, token)));
app.MapPost("/api/settings/providers/diagnostics", async (ProviderDiagnosticsService service, CancellationToken token) =>
    Results.Ok(await service.ProbeAsync(token)));
app.MapGet("/api/settings/diagnostics/overview", async (ProviderDiagnosticsService service, CancellationToken token) =>
    Results.Ok(await service.GetOverviewSnapshotAsync(token)));
app.MapPost("/api/settings/diagnostics/overview", async (ProviderDiagnosticsService service, CancellationToken token) =>
    Results.Ok(await service.ProbeOverviewAsync(token)));
app.MapGet("/api/developer/providers", async (ProviderPlaygroundService service, CancellationToken token) =>
    Results.Ok(await service.DashboardAsync(token)));
app.MapGet("/api/developer/providers/history", (int? limit, ProviderPlaygroundService service) =>
    Results.Ok(service.Recent(limit ?? 20)));
app.MapPost("/api/developer/providers/test", async (ProviderPlaygroundRequest input, ProviderPlaygroundService service, CancellationToken token) =>
    Results.Ok(await service.TestAsync(input, token)));
app.MapPost("/api/developer/providers/cache/clear", (ProviderPlaygroundService service) =>
    Results.Ok(service.ClearCache()));
app.MapGet("/api/actors/{actorId:long}/profile-preview", async (long actorId, string? source, ActorProfileProviderService service, CancellationToken token) =>
    Results.Ok(await service.PreviewAsync(actorId, source, token)));
app.MapPost("/api/actors/{actorId:long}/profile-apply", async (long actorId, ActorProfileCandidate candidate, ActorProfileProviderService service, CancellationToken token) =>
    Results.Ok(await service.ApplyAsync(actorId, candidate, token)));
app.MapPost("/api/actors/{actorId:long}/ai/complete-profile", async (long actorId, ActorProfileProviderService service, CancellationToken token) =>
    Results.Ok(await service.CompleteWithAiAsync(actorId, token)));
app.MapPost("/api/actors/profile-complete", async (ActorProfileCompleteCommand command, ActorProfileCompleteTaskService service, CancellationToken token) =>
    Results.Ok(await service.EnqueueAsync(command, token)));
app.MapPost("/api/actors/{actorId:long}/avatar/refresh", async (long actorId, ActorProfileProviderService service, CancellationToken token) =>
    Results.Ok(await service.RefreshActorAvatarAsync(actorId, token)));
app.MapGet("/api/plugins/ffmpeg/status", async (FfmpegLocator ffmpeg, FfmpegPluginSettingsService settings, CancellationToken token) => {
    FfmpegPluginSettingsDto current = await settings.ReadAsync(token);
    return Results.Ok(ffmpeg.Status(current.ExecutablePath));
});
app.MapGet("/api/plugins/ffmpeg/settings", async (FfmpegPluginSettingsService settings, CancellationToken token) =>
    Results.Ok(await settings.ReadAsync(token)));
app.MapGet("/api/movie-wall/generated-cover/settings", async (GeneratedCoverSettingsService settings, CancellationToken token) =>
    Results.Ok(await settings.ReadAsync(token)));
app.MapPut("/api/movie-wall/generated-cover/settings", async (GeneratedCoverSettingsDto command, GeneratedCoverSettingsService settings, CancellationToken token) => {
    GeneratedCoverSettingsDto saved = await settings.SaveAsync(command, token);
    return Results.Ok(saved);
});
app.MapPut("/api/plugins/ffmpeg/settings", async (FfmpegPluginSettingsDto command, FfmpegPluginSettingsService settings, CancellationToken token) =>
    Results.Ok(await settings.SaveAsync(command, token)));
app.MapPost("/api/plugins/ffmpeg/install", async (FfmpegInstallService installer, CancellationToken token) => {
    try {
        return Results.Ok(await installer.InstallWindowsAsync(cancellationToken: token));
    } catch (InvalidOperationException error) {
        return Results.BadRequest(new { code = "FFMPEG_INSTALL_UNSUPPORTED", message = error.Message });
    } catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException) {
        return Results.BadRequest(new { code = "FFMPEG_INSTALL_FAILED", message = $"下载或配置 FFmpeg 失败：{error.Message}" });
    }
});
app.MapGet("/api/plugins/ffmpeg/person-detection", (IPersonDetectionService detector) =>
    Results.Ok(new { available = detector.IsAvailable, unavailableReason = detector.UnavailableReason }));
app.MapGet("/api/settings/rename", async (RenameSettingsService settings, CancellationToken token) =>
    Results.Ok(await settings.ReadAsync(token)));
app.MapPut("/api/settings/rename", async (RenameSettingsDto command, RenameSettingsService settings, CancellationToken token) =>
    Results.Ok(await settings.SaveAsync(command, token)));
app.MapGet("/api/plugins/amane/status", async (AmaneProvider provider, MetadataProviderSettingsService settings, CancellationToken token) =>
    Results.Ok(await provider.TestConnectionAsync(new(await settings.ReadMetaTubeAsync(), await settings.ReadJavBusAsync(), Network: await settings.ReadNetworkAsync()) { Amane = await settings.ReadAmaneAsync() }, token)));
app.MapGet("/api/settings/data-safety/overview", async (DataSafetyService safety, CancellationToken token) =>
    Results.Ok(await safety.OverviewAsync(token)));
app.MapPost("/api/settings/data-safety/backup", async (BackupCreateCommand command, DataSafetyService safety, CancellationToken token) =>
    Results.Ok(await safety.CreateBackupAsync(command, token)));
app.MapPost("/api/settings/data-safety/backup/upload", async (HttpRequest request, DataSafetyService safety, CancellationToken token) => {
    IHttpMaxRequestBodySizeFeature? requestSize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (requestSize is { IsReadOnly: false }) requestSize.MaxRequestBodySize = DataSafetyService.MaximumUploadedBackupBytes;
    if (!request.HasFormContentType) return Results.BadRequest("必须使用 multipart/form-data 上传备份文件。");
    IFormFeature formFeature = new FormFeature(request, new FormOptions {
        MultipartBodyLengthLimit = DataSafetyService.MaximumUploadedBackupBytes + 1024 * 1024,
        ValueLengthLimit = int.MaxValue,
    });
    IFormFile? file = (await formFeature.ReadFormAsync(token)).Files.GetFile("file");
    if (file is null) return Results.BadRequest("备份文件缺失。");
    await using Stream content = file.OpenReadStream();
    return Results.Ok(await safety.StoreUploadedBackupAsync(content, file.FileName, file.Length, token));
}).DisableAntiforgery();
app.MapGet("/api/settings/data-safety/backup/validate", async (string path, DataSafetyService safety, CancellationToken token) =>
    Results.Ok(await safety.ValidateBackupAsync(path, token)));
app.MapPost("/api/settings/data-safety/restore-plan", async (RestorePlanCommand command, DataSafetyService safety, CancellationToken token) =>
    Results.Ok(await safety.CreateRestorePlanAsync(command, token)));
app.MapGet("/api/settings/export", async (MetadataProviderSettingsService settings, DataSafetyService safety) =>
    Results.Ok(await safety.ExportSettingsAsync(await settings.ReadMetaTubeAsync())));
app.MapPost("/api/settings/import-preview", async (JsonElement payload, DataSafetyService safety) =>
    Results.Ok(await safety.PreviewSettingsImportAsync(payload)));
app.MapGet("/api/settings/diagnostics", async (DataSafetyService safety, CancellationToken token) =>
    Results.Ok(await safety.DiagnosticsAsync(token)));
app.MapGet("/api/system/logs/cleanup-preview", (int? retentionDays, bool? includeAllHistory, LogMaintenanceService logs) =>
    Results.Ok(logs.Preview(retentionDays ?? 30, includeAllHistory == true)));
app.MapPost("/api/system/logs/cleanup", (LogCleanupCommand command, LogMaintenanceService logs) =>
    Results.Ok(logs.Cleanup(command)));
app.MapPost("/api/system/update/check", async (UpdateCheckService updates, CancellationToken token) =>
    Results.Ok(await updates.CheckAsync(token)));
app.MapPost("/api/system/update/download", (DesktopUpdateDownloadCommand command, DesktopUpdateInstallerService installer) =>
    Results.Ok(installer.StartDownload(command)));
app.MapGet("/api/system/update/download/status", (DesktopUpdateInstallerService installer) =>
    Results.Ok(installer.GetStatus()));
app.MapPost("/api/system/update/download/cancel", (DesktopUpdateInstallerService installer) =>
    Results.Ok(installer.Cancel()));

app.MapGet("/api/dashboard", async (bool? refresh, bool? userStateOnly, bool? preferFast, DashboardSnapshotService dashboards, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    DashboardDto? snapshot = userStateOnly == true
        ? await dashboards.GetUserStateSnapshotAsync(token)
        : (preferFast == true && refresh != true
            ? dashboards.GetSnapshotAndRefresh(false) ?? await dashboards.GetSnapshotAsync(false, token)
            : await dashboards.GetSnapshotAsync(refresh == true, token));
    if (snapshot is null) {
        return Results.Json(new {
            status = "pending",
            message = "首页快照正在后台生成，请稍后重试。",
            retryAfterMilliseconds = 1500,
        }, statusCode: StatusCodes.Status202Accepted);
    }
    try {
        byte[] json;
        using (PerformanceDiagnosticsRuntime.BeginSpan("Dashboard", "Read", "DASHBOARD_RESPONSE_BUILD"))
        using (PerformanceDiagnosticsRuntime.BeginSpan("Dashboard", "Read", "DASHBOARD_SERIALIZE_RESULT"))
            json = JsonSerializer.SerializeToUtf8Bytes(snapshot, webJsonOptions);
        return Results.Bytes(json, "application/json; charset=utf-8");
    } catch (Exception error) {
        PerformanceDiagnosticsRuntime.Service?.Record("Dashboard", "Read", "DASHBOARD_ERROR", 0, "Error", null,
            new Dictionary<string, object?> { ["stage"] = "DASHBOARD_SERIALIZE_RESULT", ["exceptionType"] = error.GetType().FullName, ["message"] = error.Message });
        return Results.Problem("Dashboard 响应生成失败。", statusCode: 500);
    }
});

app.MapGet("/api/search", async (string? q, int? limit, bool? entitiesOnly) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.SearchAsync(databasePath, bridgeUrl, q ?? string.Empty, Math.Clamp(limit ?? 12, 1, 48), entitiesOnly == true))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/libraries", async () => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadLibrariesAsync(databasePath))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapPost("/api/libraries", async (LibraryCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.CreateLibraryAsync(command)));
app.MapPut("/api/libraries/{libraryId:long}", async (long libraryId, LibraryCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.UpdateLibraryAsync(libraryId, command)));
app.MapGet("/api/libraries/{libraryId:long}/delete-preview", async (long libraryId, LibraryWorkflowService service) =>
    Results.Ok(await service.PreviewDeleteLibraryAsync(libraryId)));
app.MapPost("/api/libraries/{libraryId:long}/delete", async (long libraryId, LibraryDeleteCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.DeleteLibraryAsync(libraryId, command)));
app.MapGet("/api/libraries/{libraryId:long}/missing-cleanup-preview", async (long libraryId, LibraryWorkflowService service) =>
    Results.Ok(await service.PreviewMissingCleanupAsync(libraryId)));
app.MapPost("/api/libraries/{libraryId:long}/missing-cleanup", async (long libraryId, ConfirmCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.CleanupMissingAsync(libraryId, command)));
app.MapPost("/api/libraries/{libraryId:long}/scan", async (long libraryId, ScanLibraryCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.StartScanAsync(libraryId, command)));
app.MapPost("/api/libraries/scan-all", async (ScanLibraryCommand command, LibraryWorkflowService service) =>
    Results.Ok(await service.StartScanAllAsync(command)));
app.MapGet("/api/remote-connections", async (HttpContext context, RemoteConnectionService service, CancellationToken token) =>
    BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)
        ? Results.Ok(await service.ListAsync(token))
        : Results.Unauthorized());
app.MapPost("/api/remote-connections", async (RemoteConnectionCommand command, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.CreateAsync(command, token)); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapPut("/api/remote-connections/{id:long}", async (long id, RemoteConnectionCommand command, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.UpdateAsync(id, command, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapDelete("/api/remote-connections/{id:long}", async (long id, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try {
        await service.DeleteAsync(id, token);
        return Results.Ok(new { id, message = "远程连接已删除。" });
    } catch (InvalidOperationException error) {
        return Results.Conflict(new { message = error.Message });
    }
});
app.MapPost("/api/remote-connections/test", async (RemoteConnectionCommand command, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    return Results.Ok(await service.TestDraftAsync(command, token));
});
app.MapPost("/api/remote-connections/{id:long}/test", async (long id, string? networkPolicy, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.TestAsync(id, networkPolicy, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});
app.MapGet("/api/remote-connections/{id:long}/browse", async (long id, string? path, int? page, int? pageSize, bool? refresh, bool? forceRefresh, string? networkPolicy, HttpContext context, RemoteConnectionService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.BrowseAsync(id, path ?? "/", page ?? 1, pageSize ?? 100, refresh == true, networkPolicy, token, forceRefresh == true)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapGet("/api/media/{id:long}/playback", async (long id, HttpContext context, RemoteMediaStreamService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.GetPlaybackInfoAsync(id, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});
app.MapGet("/api/libraries/{libraryId:long}/cloud-scan-preview", async (long libraryId, bool? forceRefresh, HttpContext context, CloudLibraryScanService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.PreviewAsync(libraryId, forceRefresh == true, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapPost("/api/libraries/{libraryId:long}/cloud-scan-import", async (long libraryId, bool? forceRefresh, HttpContext context, CloudLibraryScanService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.ImportAsync(libraryId, forceRefresh == true, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
    catch (InvalidOperationException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapPost("/api/media/{id:long}/probe", async (long id, HttpContext context, MediaProbeService service, CancellationToken token) => {
    if (!BridgeRequestSecurity.HasValidInternalSession(context, sessionToken)) return Results.Unauthorized();
    try { return Results.Ok(await service.ProbeAsync(id, token)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (InvalidOperationException error) { return Results.BadRequest(new { message = error.Message }); }
});
app.MapGet("/api/media/{id:long}/stream-ticket", async (long id, HttpContext context, ResourceAccessTicketService tickets, RemoteMediaStreamService service, CancellationToken token) => {
    if (context.Items["LMM.HasSessionAuth"] is not true) return Results.Unauthorized();
    try { _ = await service.ResolveAsync(id, token); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    ResourceAccessTicket ticket = tickets.Issue(id, "stream", TimeSpan.FromHours(6), "video");
    return Results.Ok(new {
        token = ticket.Token,
        expiresAt = ticket.ExpiresAt,
        url = $"/api/media/{id}/stream?ticket={Uri.EscapeDataString(ticket.Token)}",
    });
});
app.MapGet("/api/media/{id:long}/cloud-subtitles", async (long id, long? mediaFileId, HttpContext context, CloudSubtitleService service, CancellationToken token) => {
    if (context.Items["LMM.HasSessionAuth"] is not true) return Results.Unauthorized();
    return Results.Ok(await service.ListAsync(id, mediaFileId ?? 0, token));
});
app.MapGet("/api/media/{id:long}/cloud-subtitles/{subtitleId:long}/content", async (long id, long subtitleId, string? download, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, CloudSubtitleService service, CancellationToken token) => {
    string supplied = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    bool validTicket = tickets.Validate(supplied, id, "subtitle", "subtitle");
    bool validSession = context.Items["LMM.HasSessionAuth"] is true && accessLock.IsUnlocked(context);
    if (!validTicket && !validSession)
        return Results.Unauthorized();
    CloudSubtitleContent content = await service.ReadAsync(id, subtitleId, token);
    if (download == "1") return Results.File(content.Content, content.ContentType, content.FileName);
    return Results.File(content.Content, content.ContentType);
});
app.MapMethods("/api/media/{id:long}/stream", ["GET", "HEAD"], async (long id, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, RemoteMediaStreamService service) => {
    string supplied = context.Items["LMM.ResourceTicket"] as string ?? "";
    bool validTicket = tickets.Validate(supplied, id, "stream", "video");
    bool validSession = context.Items["LMM.HasSessionAuth"] is true && accessLock.IsUnlocked(context);
    if (!validTicket && !validSession) return Results.Unauthorized();
    if (HttpMethods.IsGet(context.Request.Method) && validTicket) {
        context.Response.OnStarting(() => { tickets.MarkStreamRequested(supplied, id); return Task.CompletedTask; });
    }
    try {
        if (HttpMethods.IsHead(context.Request.Method)) {
            MediaPlaybackInfoDto info = await service.GetPlaybackInfoAsync(id, context.RequestAborted);
            if (info.Mode == "remote") return Results.Ok();
        }
        await service.StreamAsync(context, id, context.Request.Headers.Range.ToString(), context.RequestAborted);
        return Results.Empty;
    } catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (FileNotFoundException) { return Results.NotFound(); }
    catch (RemoteFileMissingException error) {
        return Results.Json(new { code = error.Code, message = error.Message }, statusCode: StatusCodes.Status404NotFound);
    }
    catch (HttpRequestException error) {
        RuntimeLogHub.WriteCloud("WARN", "MediaStream", $"远程网盘视频流上游请求失败 (mediaFileId={id}, status={(int?)error.StatusCode ?? 0}): {error.Message}");
        if (context.Response.HasStarted) return Results.Empty;
        return Results.Json(new { code = "REMOTE_STREAM_UPSTREAM_ERROR", message = "远程网盘视频流上游请求失败，请检查远程连接或稍后重试。" }, statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapGet("/api/settings/storage-layout/onboarding", async (SettingsSaveCoordinator coordinator, CancellationToken token) =>
    File.Exists(databasePath)
        ? Results.Ok(await coordinator.ReadStorageLayoutOnboardingStatusAsync(token))
        : Results.Ok(new StorageLayoutOnboardingStatusDto(false, "centralized", true, 0, 0)));
app.MapPost("/api/storage-layout/migration/preview", async (StorageLayoutMigrationPreviewCommand command, StorageLayoutMigrationService service, CancellationToken token) =>
    Results.Ok(await service.PreviewAsync(command, token)));
app.MapPost("/api/storage-layout/migration/execute", async (StorageLayoutMigrationExecuteCommand command, StorageLayoutMigrationService service, CancellationToken token) =>
    Results.Ok(await service.ExecuteConfirmedAsync(command, token)));

app.MapGet("/api/tasks", async (int? limit, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadTasksAsync(databasePath, limit is > 0 ? limit : null, token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapGet("/api/automation/plans", async (AutomationPlanStore store, CancellationToken token) =>
    Results.Ok(await store.ReadPlansAsync(token)));
app.MapGet("/api/automation/cleanup/items", async (AutomationCleanupStatusStore store, CancellationToken token) =>
    Results.Ok(await store.ReadAsync(token)));
app.MapPut("/api/automation/plans/{planId:long}/enabled", async (long planId, AutomationPlanEnabledCommand command, AutomationPlanStore store, CancellationToken token) =>
{
    await store.SetPlanEnabledAsync(planId, command.Enabled, token);
    return Results.Ok(await store.ReadPlanAsync(planId, token));
});
app.MapPut("/api/automation/schedules/{scheduleId:long}", async (long scheduleId, AutomationScheduleUpdateCommand command, AutomationPlanStore store, CancellationToken token) =>
{
    await store.SetScheduleAsync(scheduleId, command, token);
    return Results.Ok(await store.ReadPlansAsync(token));
});
app.MapPost("/api/automation/plans/{planId:long}/schedules/{scheduleId:long}/run-now", async (long planId, long scheduleId, UnifiedAutomationScheduler scheduler, CancellationToken token) =>
{
    string occurrenceKey = await scheduler.RunScheduleNowAsync(planId, scheduleId, token);
    return Results.Ok(new { status = "Started", occurrenceKey, message = "已立即触发计划执行，可在执行记录或任务中心查看进度。" });
});
app.MapGet("/api/automation/plans/{planId:long}/runs", async (long planId, long? scheduleId, int? limit, AutomationPlanStore store, CancellationToken token) =>
    Results.Ok(await store.ReadRunsAsync(planId, scheduleId, limit ?? 100, token)));
app.MapGet("/api/automation/runs", async (int? limit, AutomationPlanStore store, CancellationToken token) =>
    Results.Ok(await store.ReadAllRunsAsync(limit ?? 200, token)));
app.MapGet("/api/automation/custom-plans", async (CustomAutomationPlanService service, CancellationToken token) =>
    Results.Ok(await service.ReadAsync(token)));
app.MapPost("/api/automation/custom-plans", async (CustomAutomationPlanRequest request, CustomAutomationPlanService service, CancellationToken token) =>
    Results.Ok(await service.CreateAsync(request, token)));
app.MapPut("/api/automation/custom-plans/{planId:long}", async (long planId, CustomAutomationPlanRequest request, CustomAutomationPlanService service, CancellationToken token) =>
    Results.Ok(await service.UpdateAsync(planId, request, token)));
app.MapPut("/api/automation/custom-plans/{planId:long}/enabled", async (long planId, AutomationPlanEnabledCommand command, CustomAutomationPlanService service, CancellationToken token) =>
{
    await service.SetEnabledAsync(planId, command.Enabled, token);
    return Results.Ok(await service.ReadAsync(token));
});
app.MapDelete("/api/automation/custom-plans/{planId:long}", async (long planId, CustomAutomationPlanService service, CancellationToken token) =>
{
    await service.DeleteAsync(planId, token); return Results.NoContent();
});
app.MapGet("/api/health-check/latest", async (HealthCheckService service, CancellationToken token) => Results.Ok(await service.ReadLatestAsync(token)));
app.MapPost("/api/health-check/run", async (HealthCheckRunCommand? command, HealthCheckService service, CancellationToken token) =>
    Results.Ok(await service.RunAsync(command?.Full ?? true, token)));
app.MapPost("/api/smart-organization/images/repair", async (ImageRepairCommand command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.EnqueueImageRepairAsync(command, token)));
app.MapPost("/api/smart-organization/images/repair-state", async (long[] taskIds, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.ReadImageRepairStatesAsync(taskIds, token)));
app.MapPost("/api/smart-organization/images/repair-control", async (ImageRepairControl command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.ControlQueuedImageRepairsAsync(command, token)));
app.MapPost("/api/smart-organization/images/backfill-screenshots", async (SmartScreenshotBackfillCommand? command, ImageGenerationTaskService service, CancellationToken token) =>
    Results.Ok(await service.EnqueueSmartMissingScreenshotsAsync(command?.MovieIds, command?.MaxCount ?? ImageGenerationTaskService.DefaultMissingScreenshotBatchLimit, token)));
app.MapGet("/api/tasks/page", async (int? limit, int? offset, string? status, string? types, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadTasksPageAsync(databasePath, limit ?? 50, offset ?? 0, status, types, token))
    : Results.Ok(new TaskPageDto([], 0, 50, 0, [])));
app.MapGet("/api/tasks/{taskId:long}", async (long taskId, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    TaskDto? task = await ProductReader.ReadTaskAsync(databasePath, taskId, token);
    return task is null ? Results.NotFound() : Results.Ok(task);
});
app.MapGet("/api/tasks/{taskId:long}/logs", async (long taskId, int? limit, long? beforeId, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadTaskLogsAsync(databasePath, taskId, Math.Clamp(limit ?? 200, 1, 1000), token, beforeId))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapPost("/api/tasks/{taskId:long}/pause", async (long taskId, TaskCommandService service) => Results.Ok(await service.PauseAsync(taskId)));
app.MapPost("/api/tasks/{taskId:long}/resume", async (long taskId, TaskCommandService service) => Results.Ok(await service.ResumeAsync(taskId)));
app.MapPost("/api/tasks/{taskId:long}/cancel", async (long taskId, TaskCommandService service) => Results.Ok(await service.CancelAsync(taskId)));
app.MapPost("/api/tasks/{taskId:long}/retry", async (long taskId, TaskCommandService service) => Results.Ok(await service.RetryAsync(taskId)));
app.MapDelete("/api/tasks/{taskId:long}", async (long taskId, TaskCommandService service) => Results.Ok(await service.DeleteAsync(taskId)));
app.MapPost("/api/tasks/cleanup", async (TaskCleanupCommand command, TaskCommandService service) => Results.Ok(await service.CleanupAsync(command.Status, command.Types)));
app.MapPost("/api/tasks/pause-queued", async (TaskCommandService service) => Results.Ok(await service.PauseQueuedAsync()));
app.MapPost("/api/tasks/resume-paused", async (TaskCommandService service) => Results.Ok(await service.ResumePausedAsync()));
app.MapPost("/api/tasks/batch/cancel", async (IReadOnlyList<long> taskIds, TaskCommandService service) => Results.Ok(await service.CancelBatchAsync(taskIds)));
app.MapPost("/api/tasks/batch/resume", async (IReadOnlyList<long> taskIds, TaskCommandService service) => Results.Ok(await service.ResumeManyAsync(taskIds)));
app.MapPost("/api/tasks/batch/retry", async (IReadOnlyList<long> taskIds, TaskCommandService service) => Results.Ok(await service.RetryBatchAsync(taskIds)));
app.MapPost("/api/tasks/batch/cancel-sync", async (IReadOnlyList<long> taskIds, TaskCommandService service) => Results.Ok(await service.CancelSyncBatchAsync(taskIds)));
app.MapGet("/api/videos/{movieId:long}/sync/candidates", async (long movieId, string? query, string? source, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.SearchCandidatesAsync(movieId, query, source, token)));
app.MapGet("/api/videos/sync/candidate-cover/{token}", async (string token, CandidateCoverPreviewStore store, MetadataProviderSettingsService settingsService, IHttpClientFactory httpClients, CancellationToken ct) =>
    await CandidateCoverPreviewEndpoint.FetchAsync(token, store, settingsService, httpClients, ct));
app.MapPost("/api/videos/{movieId:long}/sync/candidate", async (long movieId, ApplyMetadataCandidateCommand command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.EnqueueCandidateAsync(movieId, command, token)));
app.MapPost("/api/videos/{movieId:long}/sync", async (long movieId, string? source, bool? deepRetry, MetadataSyncExecutor service) =>
    Results.Ok(await service.EnqueueAsync(movieId, deepRetry == true ? "ProblemDeepRetry" : "Manual", overwrite: false, source, deepRetry: deepRetry == true)));
app.MapPost("/api/videos/{movieId:long}/rescrape", async (long movieId, MetadataSyncExecutor service) => Results.Ok(await service.EnqueueAsync(movieId, "Rescrape", overwrite: true)));
app.MapPost("/api/videos/batch/sync", async (IReadOnlyList<long> movieIds, bool? deepRetry, MetadataSyncExecutor service) => Results.Ok(await service.EnqueueBatchAsync(movieIds, deepRetry == true)));
app.MapPost("/api/videos/batch/sync-progress", async (SyncBatchProgressCommand command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.ReadBatchProgressAsync(command.TaskIds, token)));
app.MapPost("/api/videos/library/sync", async (SyncLibraryCommand command, MetadataSyncExecutor service) => Results.Ok(await service.EnqueueLibraryAsync(command.LibraryId)));
app.MapPost("/api/videos/filter-sync/preview", async (FilteredMovieSyncCommand command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.PreviewFilteredAsync(command, token)));
app.MapPost("/api/videos/filter-sync", async (FilteredMovieSyncCommand command, MetadataSyncExecutor service, CancellationToken token) =>
    Results.Ok(await service.EnqueueFilteredAsync(command, token)));
app.MapPost("/api/videos/filter-images/screenshot", async (FilteredMovieSyncCommand command, ImageGenerationTaskService service, CancellationToken token) =>
    Results.Ok(await service.EnqueueFilteredScreenshotsAsync(command, token)));
app.MapPost("/api/libraries/{libraryId:long}/cloud-screenshots", async (long libraryId, CloudLibraryScreenshotBatchCommand? command, ImageGenerationTaskService service, CancellationToken token) =>
    Results.Ok(await service.EnqueueCloudLibraryScreenshotsAsync(libraryId, command, token)));
app.MapPost("/api/search/filtered-ids", async (FilteredMovieSyncCommand command, CancellationToken token) =>
{
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    IReadOnlyList<long> ids = await ProductReader.ReadAdvancedSearchMovieIdsAsync(
        databasePath, command.Query ?? "", command.ActorId, command.TagId, command.DirectorId, command.MovieTagId,
        command.CustomTagId, command.SeriesId, command.Favorite, command.Watched, command.RatingMin ?? 0,
        command.RatingFilter ?? "all", command.Metadata ?? "all", command.FileStatus ?? "all",
        command.MetadataStatus ?? "all", command.LibraryId, command.Sort ?? "newest", command.GenreId, command.StudioId,
        command.ImageStatus ?? "all", command.RecentDays, command.PlayedWithinDays, token);
    return Results.Ok(new { total = ids.Count, movieIds = ids });
});
app.MapGet("/api/libraries/{libraryId:long}/folder-ids", async (long libraryId, string? path, CancellationToken token) =>
{
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    IReadOnlyList<long> ids = await ProductReader.ReadFolderDirectMovieIdsAsync(databasePath, libraryId, path, token);
    return Results.Ok(new { total = ids.Count, movieIds = ids });
});
app.MapGet("/api/orphan-resources/tasks/{id:long}", async (long id, SafeDeleteWorkflowService workflow, CancellationToken ct) => Results.Ok(await workflow.ReadOrphanTaskAsync(id, ct)));
app.MapGet("/api/orphan-resources/summary", async (SafeDeleteWorkflowService service,CancellationToken token) => Results.Ok(await service.OrphanSummaryAsync(token)));
app.MapGet("/api/orphan-resources", async (string? kind,string? classification,int? limit,int? offset,SafeDeleteWorkflowService service,CancellationToken token) => Results.Ok(await service.OrphanPageAsync(kind,classification,limit??200,offset??0,token)));
app.MapGet("/api/orphan-resources/movie-records/count", async (OrphanMovieCleanupService cleanup, CancellationToken token) =>
    Results.Ok(new { count = await cleanup.CountOrphanRecordsAsync(token) }));
app.MapPost("/api/orphan-resources/movie-records/preview", async (OrphanMovieCleanupService cleanup, CancellationToken token) =>
    Results.Ok(await cleanup.PreviewAsync(token)));
app.MapPost("/api/orphan-resources/movie-records/cleanup", async (OrphanMovieCleanupConfirmCommand command, OrphanMovieCleanupService cleanup, CancellationToken token) =>
    Results.Ok(await cleanup.ExecuteConfirmedAsync(command.ConfirmationToken, token)));
app.MapPost("/api/orphan-resources/scan", async (SafeDeleteWorkflowService service,CancellationToken token) => Results.Ok(await service.StartOrphanScanAsync(token)));
app.MapPost("/api/orphan-resources/preview", async (OrphanCleanCommand command,SafeDeleteWorkflowService service,CancellationToken token) => Results.Ok(await service.PreviewOrphanCleanAsync(command,token)));
app.MapPost("/api/orphan-resources/execute", async (OrphanCleanConfirm command,SafeDeleteWorkflowService service,CancellationToken token) => Results.Ok(await service.ExecuteOrphanCleanAsync(command,token)));
app.MapPost("/api/orphan-resources/clean-missing", async (OrphanMissingCleanCommand command, SafeDeleteWorkflowService service, CancellationToken token) => Results.Ok(await service.CleanMissingOrphanHistoryAsync(command, token)));

app.MapPost("/api/delete/wall-count", async (DeleteWallCountCommand command, CancellationToken ct) => Results.Ok(new { total = await ProductReader.ReadDeleteWallCountAsync(databasePath, command.Filters, command.ExcludedMovieIds, ct) }));
app.MapPost("/api/delete/missing-movies/preview", async (MissingMoviesPurgePreviewCommand command, LibraryWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.PreviewMissingMoviesPurgeAsync(command, token)));
app.MapPost("/api/delete/missing-movies/execute", async (MissingMoviesPurgeExecuteCommand command, LibraryWorkflowService service, SafeDeleteWorkflowService safeDelete, VisualDuplicateService visual, CancellationToken token) =>
{
    MissingMoviesPurgeResult result = await service.ExecuteMissingMoviesPurgeAsync(command, token);
    if (result.DeletedMovieIds is { Count: > 0 }) {
        safeDelete.ScheduleExternalDeletedMovieCleanup(result.DeletedMovieIds);
        visual.NotifyMoviesDeleted(result.DeletedMovieIds);
    }
    return Results.Ok(result);
});
app.MapGet("/api/delete/tasks/active", async (SafeDeleteWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.ActiveDeleteStatesAsync(token)));
app.MapGet("/api/delete/tasks/{id:long}/state", async (long id, SafeDeleteWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.ReadDeleteStateAsync(id, token)));

app.MapPost("/api/delete/preview", async (SafeDeletePreviewCommand command, SafeDeleteWorkflowService service, CancellationToken token) =>
{
    try { return Results.Ok(await service.PreviewAsync(command, token)); }
    catch (PlatformNotSupportedException error) { return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status422UnprocessableEntity); }
});
app.MapPost("/api/delete/execute", async (SafeDeleteExecuteRequest command, SafeDeleteWorkflowService service, CancellationToken token) =>
{
    try { return Results.Ok(await service.ExecuteAsync(command, token)); }
    catch (PlatformNotSupportedException error) { return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status422UnprocessableEntity); }
});
app.MapPost("/api/videos/{movieId:long}/images/{imageType}/replace", async (long movieId, string imageType, ImageReplaceCommand command, ImageWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.ReplaceAsync(movieId, imageType, command.Path, token)));
app.MapPost("/api/videos/{movieId:long}/images/{imageType}/upload", async (long movieId, string imageType, bool? force, HttpRequest request, ImageWorkflowService service, CancellationToken token) => {
    IHttpMaxRequestBodySizeFeature? requestSize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (requestSize is { IsReadOnly: false }) requestSize.MaxRequestBodySize = 65L * 1024 * 1024;
    if (!request.HasFormContentType) return Results.BadRequest("必须使用 multipart/form-data。");
    IFormFile? file = (await request.ReadFormAsync(token)).Files.GetFile("file");
    if (file is null) return Results.BadRequest("图片文件缺失。");
    await using StagedImageUpload staged = await ImageUploadStaging.StageAsync(file, token);
    return Results.Ok(await service.ReplaceAsync(movieId, imageType, staged.Path, token, allowOverwriteLocked: force ?? false));
}).DisableAntiforgery();
app.MapPost("/api/videos/{movieId:long}/images/{imageType}/generate", async (long movieId, string imageType, bool? force, ImageGenerationTaskService service, CancellationToken token) =>
    Results.Ok(await service.EnqueueAsync(movieId, imageType, token, force ?? false)));
app.MapPost("/api/videos/{movieId:long}/images/gif/capture", async (long movieId, VideoGifCaptureCommand command, ImageGenerationTaskService service, CancellationToken token) => {
    return Results.Ok(await service.CaptureGifClipAsync(movieId, command.StartSeconds, command.DurationSeconds, token));
});
app.MapGet("/api/image-assets/{imageId:long}/delete-preview", async (long imageId, ImageWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.PreviewDeleteAsync(imageId, token)));
app.MapPost("/api/image-assets/{imageId:long}/delete", async (long imageId, ImageDeleteCommand command, ImageWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.DeleteAsync(imageId, command.ConfirmationToken, token)));
app.MapPost("/api/image-assets/{imageId:long}/reveal", async (long imageId, ImageWorkflowService service, PlatformCommandService platform, CancellationToken token) =>
    Results.Ok(await service.RevealAsync(imageId, platform, token)));
app.MapPost("/api/image-assets/{imageId:long}/open-directory", async (long imageId, ImageWorkflowService service, PlatformCommandService platform, CancellationToken token) =>
    Results.Ok(await service.OpenDirectoryAsync(imageId, platform, token)));

app.MapPost("/api/platform/open-directory", (PlatformPathCommand command, PlatformCommandService platform) =>
    Results.Ok(platform.OpenDirectory(command.Path)));
app.MapPost("/api/platform/reveal-file", (PlatformPathCommand command, PlatformCommandService platform) =>
    Results.Ok(platform.RevealFile(command.Path)));
app.MapPost("/api/platform/open-url", (PlatformUrlCommand command, PlatformCommandService platform) =>
    Results.Ok(platform.OpenUrl(command.Url)));

app.MapGet("/api/entities/all", async (string? search, string? sort, long? libraryId, int? limit, int? offset, string? types, bool? favoriteOnly) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    return Results.Ok(await ProductReader.ReadAllEntitiesPageAsync(databasePath, bridgeUrl, search ?? "", sort ?? "count", Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0), libraryId, types, favoriteOnly == true));
});

app.MapGet("/api/entities/{entityType}", async (string entityType, string? search, string? sort, long? libraryId, long? categoryId, int? limit, int? offset, bool? favoriteOnly) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    if (entityType is not ("actors" or "tags" or "custom-tags" or "movie-tags" or "genres" or "directors" or "series" or "studios")) return Results.BadRequest("仅支持 actors、directors、series、studios、genres、tags 或 movie-tags。");
    return Results.Ok(await ProductReader.ReadEntitiesPageAsync(databasePath, bridgeUrl, entityType, search ?? "", sort ?? "count", Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0), libraryId, categoryId, favoriteOnly == true));
});

app.MapPut("/api/favorites/entities/{entityType}/{entityId:long}", async (string entityType, long entityId, EntityFavoriteCommand command, ProductWriter writer, CancellationToken token) =>
    File.Exists(databasePath)
        ? Results.Ok(await writer.SetEntityFavoriteAsync(entityType, entityId, command.Favorite, token))
        : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/entities/{entityType}/{entityId:long}/movies", async (string entityType, long entityId, int? limit, int? offset) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    if (entityType is not ("actors" or "tags" or "custom-tags" or "movie-tags" or "genres" or "directors" or "series" or "studios")) return Results.BadRequest("仅支持 actors、directors、series、studios、genres、tags 或 movie-tags。");
    return Results.Ok(await ProductReader.ReadEntityMoviesAsync(databasePath, bridgeUrl, entityType, entityId, Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0)));
});
app.MapGet("/api/videos/{movieId:long}/tag-suggestions", async (long movieId) => Results.Ok(await ProductReader.ReadTagSuggestionsAsync(databasePath, movieId)));
app.MapGet("/api/recommendations/personal", async (int? limit, string? excludeIds) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    int requestedLimit = Math.Clamp(limit ?? 12, 1, 24);
    long[] excluded = (excludeIds ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => long.TryParse(value, out long id) ? id : 0)
        .Where(id => id > 0)
        .Distinct()
        .ToArray();
    IReadOnlyList<PersonalRecommendationDto> results = await ProductReader.ReadPersonalRecommendationsAsync(
        databasePath, bridgeUrl, requestedLimit, excluded);
    if (results.Count < requestedLimit && excluded.Length > 0) {
        var haveIds = new HashSet<long>(results.Select(item => item.Item.DataId));
        IReadOnlyList<PersonalRecommendationDto> wrap = await ProductReader.ReadPersonalRecommendationsAsync(
            databasePath, bridgeUrl, requestedLimit, null);
        var combined = results.ToList();
        foreach (PersonalRecommendationDto candidate in wrap) {
            if (combined.Count >= requestedLimit) break;
            if (haveIds.Add(candidate.Item.DataId)) combined.Add(candidate);
        }
        results = combined;
    }
    return Results.Ok(results);
});
app.MapPost("/api/recommendations/{movieId:long}/dismiss", async (long movieId, ProductWriter writer, DashboardSnapshotService dashboards) => {
    await writer.DismissRecommendationAsync(movieId);
    dashboards.RemoveRecommendationAndInvalidate(movieId);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/collections/{kind}", async (string kind, int? limit, int? offset) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    if (kind is not ("favorites" or "history")) return Results.BadRequest("仅支持 favorites 或 history。");
    return Results.Ok(await ProductReader.ReadCollectionAsync(databasePath, bridgeUrl, kind, Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0)));
});

app.MapDelete("/api/collections/history", async (ProductWriter writer) =>
    File.Exists(databasePath)
        ? Results.Ok(await writer.ClearPlaybackHistoryAsync())
        : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/search/advanced", async (string? q, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? genreId, long? seriesId, long? studioId, bool? favorite, bool? watched, double? ratingMin,
    string? metadata, string? fileStatus, string? metadataStatus, string? imageStatus, int? recentDays, int? playedWithinDays, string? ratingFilter, long? libraryId, string? sort, int? limit, int? offset, bool? collapseFolders, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.AdvancedSearchAsync(databasePath, bridgeUrl, q ?? "", actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite,
        watched, Math.Clamp(ratingMin ?? 0, 0, 5), ratingFilter ?? "all", metadata ?? "all", fileStatus ?? "all", metadataStatus ?? "all", libraryId, sort ?? "newest",
        Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0), genreId, studioId, token, imageStatus ?? "all", recentDays, playedWithinDays, collapseFolders == true))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapPost("/api/search/ai-parse", async (AiNaturalSearchCommand command, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.ParseNaturalSearchAsync(command.Query ?? "", token)));

app.MapGet("/api/libraries/{libraryId:long}/folder-page", async (long libraryId, string? path, string? sort, int? limit, int? offset, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadFolderPageAsync(databasePath, bridgeUrl, libraryId, path, sort, Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0), token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/libraries/{libraryId:long}/folder-collection", async (long libraryId, string path, string? subfolder, string? q, string? ratingFilter, string? imageStatus, string? sort, int? limit, int? offset, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadFolderCollectionDetailAsync(databasePath, bridgeUrl, libraryId, path, subfolder, q ?? "", ratingFilter ?? "all", imageStatus ?? "all", sort ?? "title:asc", Math.Clamp(limit ?? 48, 1, 96), Math.Max(offset ?? 0, 0), token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/libraries/{libraryId:long}/folder-collection-ids", async (long libraryId, string path, string? subfolder, string? q, string? ratingFilter, string? imageStatus, string? sort, CancellationToken token) =>
{
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    IReadOnlyList<long> ids = await ProductReader.ReadFolderCollectionMovieIdsAsync(databasePath, libraryId, path, subfolder, q ?? "", ratingFilter ?? "all", imageStatus ?? "all", sort ?? "title:asc", token);
    return Results.Ok(new { total = ids.Count, movieIds = ids });
});

app.MapPut("/api/libraries/{libraryId:long}/folder-collection/cover", async (long libraryId, FolderCollectionCoverCommand command, ProductWriter writer, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    try {
        MutationResult result = await writer.SetFolderCollectionCoverAsync(libraryId, command.Path, command.MovieId, token);
        return Results.Ok(new { libraryId, folderPath = command.Path, customCoverMovieId = (long?)command.MovieId, message = result.Message });
    } catch (ArgumentException error) {
        return Results.BadRequest(new { code = "INVALID_FOLDER_COVER", message = CleanArgumentMessage(error) });
    }
});

app.MapDelete("/api/libraries/{libraryId:long}/folder-collection/cover", async (long libraryId, string path, ProductWriter writer, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    try {
        MutationResult result = await writer.ClearFolderCollectionCoverAsync(libraryId, path, token);
        return Results.Ok(new { libraryId, folderPath = path, customCoverMovieId = (long?)null, message = result.Message });
    } catch (ArgumentException error) {
        return Results.BadRequest(new { code = "INVALID_FOLDER_COVER", message = CleanArgumentMessage(error) });
    }
});

app.MapGet("/api/search/random", async (string? q, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? genreId, long? seriesId, long? studioId, bool? favorite, bool? watched, double? ratingMin,
    string? metadata, string? fileStatus, string? metadataStatus, string? imageStatus, int? recentDays, int? playedWithinDays, string? ratingFilter, long? libraryId, string? sort, int? limit) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadRandomMovieAsync(databasePath, bridgeUrl, q ?? "", actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite,
        watched, Math.Clamp(ratingMin ?? 0, 0, 5), ratingFilter ?? "all", metadata ?? "all", fileStatus ?? "all", metadataStatus ?? "all", libraryId, sort ?? "newest",
        Math.Clamp(limit ?? 24, 1, 96), genreId, studioId, imageStatus ?? "all", recentDays, playedWithinDays))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/metadata/overview", async () => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadMetadataOverviewAsync(databasePath))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/diagnostics", async (bool? deep) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadDiagnosticsAsync(databasePath, deep == true))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/duplicates", async (string? rule, int? limit) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadDuplicateResultsAsync(databasePath, rule ?? "all", Math.Clamp(limit ?? 100, 1, 200)))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapGet("/api/duplicates/multi-file", async (string? bucket, string? edition, long? libraryId, string? keepStrategy, int? limit) => File.Exists(databasePath)
    ? Results.Ok(await ProductReader.ReadMultiFileDuplicatesAsync(databasePath, bucket ?? "all", edition ?? "all", libraryId, keepStrategy ?? "quality", Math.Clamp(limit ?? 200, 1, 500)))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapPost("/api/duplicates/multi-file/clear-part-index", async (ProductWriter.ClearSuspectPartIndexCommand command, ProductWriter writer, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await writer.ClearSuspectPartIndexAsync(command, token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapPost("/api/duplicates/multi-file/visual-verify", async (MultiFileVisualVerifyCommand command, VisualDuplicateService visual, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await visual.VerifyMultiFileMoviesAsync(command, token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapPost("/api/duplicates/visual/scan", async (VisualDuplicateScanCommand? command, VisualDuplicateService visual, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await visual.StartScanAsync(command, token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapGet("/api/duplicates/visual/status", async (VisualDuplicateService visual, CancellationToken token) => Results.Ok(await visual.GetStatusSyncedAsync(token)));
app.MapPost("/api/duplicates/visual/cancel", async (VisualDuplicateService visual, CancellationToken token) => Results.Ok(await visual.CancelAsync(token)));

app.MapGet("/api/maintenance/report", async (int? limit, int? offset) => File.Exists(databasePath)
    ? Results.Ok(await MaintenanceReader.ReadAsync(databasePath, imageRoot, bridgeUrl, Math.Clamp(limit ?? 50, 1, 200), Math.Max(offset ?? 0, 0)))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapGet("/api/maintenance/actor-profile-issues", async () => File.Exists(databasePath)
    ? Results.Ok(await MaintenanceReader.ReadActorProfileIssuesAsync(databasePath))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapGet("/api/maintenance/movie-issues", async (CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await MaintenanceReader.ReadMovieIssuesAsync(databasePath, token))
    : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapGet("/api/smart-organization", async Task<IResult> (string? category, int? limit, bool? refresh, VisualDuplicateService visual, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    return await SmartOrganizationHttp.RespondAsync(async () => {
        SmartOrganizationReportDto report = await SmartOrganizationReader.ReadAsync(
            databasePath,
            category,
            limit is null or <= 0 ? 0 : Math.Clamp(limit.Value, 1, 100_000),
            CancellationToken.None,
            refresh == true);
        VisualDuplicateStatusDto visualStatus = await visual.GetStatusSyncedAsync(CancellationToken.None);
        return SmartOrganizationReader.WithVisualDuplicates(report, visualStatus.Groups.Count);
    }, token);
});
app.MapPost("/api/smart-organization/metadata/ignore", async (MetadataHealthIgnoreCommand command,
    MetadataHealthAnalysisService healthService, DashboardSnapshotService dashboards, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    MetadataHealthIgnoreResult result = await MetadataHealthRules.UpdateIgnoredMovieIdsAsync(databasePath, command.MovieIds, true, token);
    if (result.Changed) {
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        healthService.Invalidate();
        dashboards.Invalidate();
    }
    return Results.Ok(result);
});
app.MapPost("/api/smart-organization/metadata/unignore", async (MetadataHealthIgnoreCommand command,
    MetadataHealthAnalysisService healthService, DashboardSnapshotService dashboards, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    MetadataHealthIgnoreResult result = await MetadataHealthRules.UpdateIgnoredMovieIdsAsync(databasePath, command.MovieIds, false, token);
    if (result.Changed) {
        LibraryCacheVersion.BumpMetadata(databasePath);
        SmartOrganizationReader.Invalidate(databasePath);
        healthService.Invalidate();
        dashboards.Invalidate();
    }
    return Results.Ok(result);
});

app.MapGet("/api/metadata/health", async (MetadataHealthAnalysisService service, CancellationToken token) => File.Exists(databasePath)
    ? Results.Ok(await service.GetAsync(token))
    : Results.NotFound());
app.MapGet("/api/metadata/health/analysis", (MetadataHealthAnalysisService service) => Results.Ok(service.GetState()));
app.MapPost("/api/metadata/health/analysis", (MetadataHealthAnalysisService service) => Results.Ok(service.Start()));
app.MapPost("/api/metadata/health/analysis/cancel", (MetadataHealthAnalysisService service) => Results.Ok(service.Cancel()));
app.MapGet("/api/metadata/health/storage", async (MediaStoragePathResolver resolver, CancellationToken token) =>
    Results.Ok(await resolver.AvailabilityAsync(token)));
app.MapGet("/api/platform/path-exists", (string path) => Results.Ok(new { path, exists = File.Exists(path) }));

app.MapGet("/api/library/summary", async () => {
    if (!File.Exists(databasePath))
        return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);

    await using var connection = await OpenReadOnlyAsync(databasePath);
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM Movies";
    long count = (long)(await command.ExecuteScalarAsync() ?? 0L);
    return Results.Ok(new { videoCount = count, databasePath, readOnly = true });
});

app.MapGet("/api/videos", async (int? limit, int? offset, string? search, string? sort) => {
    if (!File.Exists(databasePath))
        return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);

    int take = Math.Clamp(limit ?? 24, 1, 96);
    int skip = Math.Max(0, offset ?? 0);
    return Results.Ok(await ProductReader.ReadVideosPageAsync(databasePath, bridgeUrl, search ?? "", sort ?? "newest", take, skip));
});

app.MapGet("/api/videos/cards", async (string? ids) => {
    if (!File.Exists(databasePath)) return Results.Problem("Database is unavailable.", statusCode: 503);
    long[] movieIds = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => long.TryParse(value, out long id) ? id : 0).Where(id => id > 0).Distinct().Take(96).ToArray();
    return Results.Ok(await ProductReader.ReadCardsByIdsAsync(databasePath, bridgeUrl, movieIds));
});

app.MapGet("/api/videos/{movieId:long}", async (long movieId, IMovieNumberExtractor extractor) => {
    if (!File.Exists(databasePath)) return Results.NotFound();
    MovieDetailDto? detail = await ProductReader.ReadMovieAsync(databasePath, bridgeUrl, movieId, extractor);
    return detail is null ? Results.NotFound() : Results.Ok(detail);
});
app.MapPost("/api/videos/{movieId:long}/probe-media-files", async (long movieId, ImageGenerationTaskService generator, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.NotFound();
    return Results.Ok(await generator.ProbeMovieMediaFilesAsync(movieId, token));
});

app.MapGet("/api/movie-groups", async (long? movieId, MovieGroupingWorkflowService service) =>
    Results.Ok(await service.ReadAsync(movieId)));
app.MapPost("/api/movie-groups", async (MovieGroupCommand command, MovieGroupingWorkflowService service) =>
    Results.Ok(await service.CreateAsync(command)));
app.MapPost("/api/movie-groups/{groupId:long}/members", async (long groupId, MovieGroupCommand command, MovieGroupingWorkflowService service) =>
    Results.Ok(await service.AddAsync(groupId, command)));
app.MapDelete("/api/movie-groups/{groupId:long}/members/{movieId:long}", async (long groupId, long movieId, MovieGroupingWorkflowService service) =>
    Results.Ok(await service.RemoveAsync(groupId, movieId)));
app.MapDelete("/api/movie-groups/{groupId:long}", async (long groupId, MovieGroupingWorkflowService service) =>
    Results.Ok(await service.DeleteAsync(groupId)));

app.MapGet("/api/videos/{movieId:long}/neighbors", async (long movieId, string? q, long? actorId, long? tagId, long? directorId, long? movieTagId, long? customTagId, long? genreId, long? seriesId, long? studioId, bool? favorite, bool? watched, double? ratingMin,
    string? metadata, string? fileStatus, string? metadataStatus, string? imageStatus, int? recentDays, int? playedWithinDays, string? ratingFilter, long? libraryId, string? sort) =>
    File.Exists(databasePath)
        ? Results.Ok(await ProductReader.ReadNeighborsAsync(databasePath, movieId, q ?? "", actorId, tagId, directorId, movieTagId, customTagId, seriesId, favorite,
            watched, Math.Clamp(ratingMin ?? 0, 0, 5), ratingFilter ?? "all", metadata ?? "all", fileStatus ?? "all", metadataStatus ?? "all", libraryId, sort ?? "newest", genreId, studioId, imageStatus ?? "all", recentDays, playedWithinDays))
        : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));

app.MapPost("/api/videos/{movieId:long}/number/reidentify", async (long movieId, MovieNumberManagementService service) =>
    Results.Ok(await service.ReidentifyAsync(movieId)));
app.MapPut("/api/videos/{movieId:long}/number", async (long movieId, MovieNumberUpdateCommand command, MovieNumberManagementService service) =>
    Results.Ok(await service.ReidentifyAsync(movieId, command.Number)));
app.MapPost("/api/maintenance/number-repair/preview", async (BatchNumberRepairPreviewCommand? command, MovieNumberManagementService service, CancellationToken token) =>
    Results.Ok(await service.PreviewBatchRepairAsync(command ?? new(), token)));
app.MapPost("/api/maintenance/number-repair/execute", async (BatchNumberRepairExecuteCommand command, MovieNumberManagementService service, CancellationToken token) =>
    Results.Ok(await service.ExecuteBatchRepairAsync(command, token)));
app.MapPost("/api/tags/apply-filename-suffixes", async (long? libraryId, HttpRequest request, CancellationToken token) => {
    long? effectiveLibraryId = libraryId;
    if (effectiveLibraryId is null && request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) {
        try {
            FilenameSuffixBackfillCommand? body = await JsonSerializer.DeserializeAsync<FilenameSuffixBackfillCommand>(request.Body, webJsonOptions, token);
            if (body?.LibraryId is > 0) effectiveLibraryId = body.LibraryId;
        } catch { /* ignore empty/invalid optional body */ }
    }
    return Results.Ok(await FilenameSuffixTagService.BackfillAllMoviesAsync(databasePath, effectiveLibraryId, token));
});

app.MapPatch("/api/videos/{movieId:long}/state", async (long movieId, UserStateCommand command, ProductWriter writer) =>
    Results.Ok(await writer.SetUserStateAsync(movieId, command)));

app.MapPost("/api/videos/batch/favorite", async (BatchFavoriteCommand command, ProductWriter writer) =>
    Results.Ok(await writer.SetFavoritesAsync(command)));
app.MapPost("/api/videos/batch/rating", async (BatchRatingCommand command, ProductWriter writer) => Results.Ok(await writer.SetRatingsAsync(command)));

app.MapGet("/api/tags/groups", async (TagCatalogService catalog) => Results.Ok(await catalog.ReadGroupsAsync()));
app.MapGet("/api/tags/{tagId:long}/movie-ids", async (long tagId, TagCatalogService catalog, CancellationToken token) =>
    Results.Ok(new { tagId, movieIds = await catalog.ReadTagMovieIdsAsync(tagId, token) }));
app.MapPost("/api/tag-categories", async (TagCategoryCommand command, TagCatalogService catalog) => { var result = await catalog.CreateCategoryAsync(command); return Results.Ok(new { id = result.Id, result.Result.Changed, result.Result.AuditId, result.Result.Message }); });
app.MapPut("/api/tag-categories/{categoryId:long}", async (long categoryId, TagCategoryCommand command, TagCatalogService catalog) => Results.Ok(await catalog.UpdateCategoryAsync(categoryId, command)));
app.MapPost("/api/tag-categories/{categoryId:long}/move", async (long categoryId, TagCategoryMoveCommand command, TagCatalogService catalog) => Results.Ok(await catalog.MoveCategoryAsync(categoryId, command)));
app.MapPut("/api/tag-categories/{categoryId:long}/order", async (long categoryId, TagCategoryOrderCommand command, TagCatalogService catalog) => Results.Ok(await catalog.ReorderCategoryAsync(categoryId, command)));
app.MapPut("/api/tag-categories/{categoryId:long}/tags/order", async (long categoryId, TagCategoryTagsOrderCommand command, TagCatalogService catalog) => Results.Ok(await catalog.ReorderCategoryTagsAsync(categoryId, command)));
app.MapDelete("/api/tag-categories/{categoryId:long}", async (long categoryId, TagCatalogService catalog) => Results.Ok(await catalog.DeleteCategoryAsync(categoryId, new(true))));
app.MapPut("/api/tags/{tagId:long}/category", async (long tagId, TagCategoryAssignmentCommand command, TagCatalogService catalog) => Results.Ok(await catalog.AssignTagAsync(tagId, command)));
app.MapPost("/api/tags/merge", async (TagMergeCommand command, TagCatalogService catalog) => Results.Ok(await catalog.MergeAsync(command)));

app.MapPost("/api/tags", async (TagCommand command, ProductWriter writer) => {
    var created = await writer.CreateTagAsync(command);
    return Results.Ok(new { id = created.Id, created.Result.Changed, created.Result.AuditId, created.Result.Message });
});
app.MapPut("/api/tags/{tagId:long}", async (long tagId, TagCommand command, ProductWriter writer) =>
    Results.Ok(await writer.UpdateTagAsync(tagId, command)));
app.MapGet("/api/tags/{tagId:long}/delete-preview", async (long tagId, ProductWriter writer) =>
    Results.Ok(await writer.PreviewDeleteTagAsync(tagId)));
app.MapPost("/api/tags/{tagId:long}/delete", async (long tagId, ConfirmCommand command, ProductWriter writer) =>
    Results.Ok(await writer.DeleteTagAsync(tagId, command)));
app.MapPost("/api/operations/{auditId:long}/rollback", async (long auditId, ProductWriter writer) =>
    Results.Ok(await writer.RollbackAsync(auditId)));
app.MapPatch("/api/videos/{movieId:long}/tags", async (long movieId, MovieTagsCommand command, ProductWriter writer) =>
    Results.Ok(await writer.UpdateMovieTagsAsync(movieId, command)));
app.MapPost("/api/videos/batch/tags", async (BatchTagsCommand command, ProductWriter writer) =>
    Results.Ok(await writer.UpdateBatchTagsAsync(command)));

app.MapGet("/api/actors/groups", async (ActorCatalogService catalog) => Results.Ok(await catalog.ReadGroupsAsync(bridgeUrl)));
app.MapPost("/api/actor-categories", async (ActorCategoryCommand command, ActorCatalogService catalog) => {
    var result = await catalog.CreateCategoryAsync(command);
    return Results.Ok(new { id = result.Id, result.Result.Changed, result.Result.AuditId, result.Result.Message });
});
app.MapPut("/api/actor-categories/{categoryId:long}", async (long categoryId, ActorCategoryCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.UpdateCategoryAsync(categoryId, command)));
app.MapPut("/api/actor-categories/{categoryId:long}/order", async (long categoryId, ActorCategoryOrderCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.ReorderCategoryAsync(categoryId, command)));
app.MapDelete("/api/actor-categories/{categoryId:long}", async (long categoryId, ActorCatalogService catalog) =>
    Results.Ok(await catalog.DeleteCategoryAsync(categoryId)));
app.MapPost("/api/actors", async (CustomActorCreateCommand command, ActorCatalogService catalog) => {
    var result = await catalog.CreateCustomActorAsync(command);
    return Results.Ok(new { id = result.Id, promoted = result.Promoted, linkedMovies = result.LinkedMovies, result.Result.Changed, result.Result.AuditId, result.Result.Message });
});
app.MapPut("/api/actors/{actorId:long}", async (long actorId, ActorCommand command, ProductWriter writer) =>
    Results.Ok(await writer.UpdateActorAsync(actorId, command)));
app.MapPut("/api/actors/{actorId:long}/category", async (long actorId, ActorCategoryAssignmentCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.AssignCategoryAsync(actorId, command)));
app.MapGet("/api/actors/duplicates", async (ActorCatalogService catalog) =>
    Results.Ok(await catalog.ReadDuplicateGroupsAsync(bridgeUrl)));
app.MapPost("/api/actors/ai/suggest-duplicates", async (string? query, int? limit, int? offset, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.SuggestActorDuplicatesAsync(query, limit ?? 100, offset ?? 0, token)));
app.MapPost("/api/actors/ai/suggest-duplicates/start", async (string? query, AiActorDuplicateTaskService service, CancellationToken token) =>
    Results.Ok(await service.StartScanAsync(query, token)));
app.MapGet("/api/actors/ai/suggest-duplicates/latest", async (AiActorDuplicateTaskService service, CancellationToken token) =>
    Results.Ok(await service.GetLatestResultAsync(token)));
app.MapPost("/api/actors/{actorId:long}/link-matched", async (long actorId, ActorCatalogService catalog) =>
    Results.Ok(await catalog.LinkMatchedMoviesAsync(actorId)));
app.MapGet("/api/actors/library-folders", async (string? query, int? limit, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.ListLibraryFoldersAsync(query, limit ?? 200, token)));
app.MapPost("/api/actors/{actorId:long}/link-folders", async (long actorId, ActorLinkFoldersCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.LinkActorToFoldersAsync(actorId, command.FolderPaths, command.Folders, token)));
app.MapPost("/api/actors/link-matched-all", async (ActorCatalogService catalog) =>
    Results.Ok(await catalog.LinkAllCustomActorsMatchedMoviesAsync()));
app.MapPost("/api/actors/merge", async (ActorMergeCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.MergeAsync(command)));
app.MapGet("/api/actors/{actorId:long}/delete-preview", async (long actorId, ActorCatalogService catalog) =>
    Results.Ok(await catalog.PreviewDeleteAsync(actorId)));
app.MapPost("/api/actors/{actorId:long}/delete", async (long actorId, ActorDeleteCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.DeleteAsync(actorId, command)));
app.MapGet("/api/actors/empty-preview", async (bool? includeCustom, bool? includeUserEdited, bool? includeFavorites, bool? includeMaleActors, bool? includeDirtyNames, bool? includeAmateurNames, bool? includeShortKanaBuckets, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.PreviewEmptyActorsCleanAsync(includeCustom ?? false, includeUserEdited ?? false, token, includeFavorites ?? false, includeMaleActors ?? false, includeDirtyNames ?? false, includeAmateurNames ?? false, includeShortKanaBuckets ?? false)));
app.MapPost("/api/actors/empty-clean", async (EmptyActorCleanCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.CleanEmptyActorsAsync(command, token)));
app.MapGet("/api/actors/profile-pollution/preview", async (ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.PreviewProfilePollutionAsync(token)));
app.MapPost("/api/actors/profile-pollution/repair", async (ActorProfilePollutionRepairCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.RepairProfilePollutionAsync(command, token)));
app.MapPost("/api/actors/{actorId:long}/unlink-movies", async (long actorId, ActorUnlinkMoviesCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.UnlinkMoviesAsync(actorId, command, token)));
app.MapGet("/api/actors/maintenance/mislinked-movies/preview", async (ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.PreviewMislinkedActorMoviesAsync(token)));
app.MapPost("/api/actors/maintenance/mislinked-movies/unlink", async (MislinkedActorMoviesUnlinkCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.UnlinkMislinkedActorMoviesAsync(command, token)));
app.MapGet("/api/actors/maintenance/recalibrate-movies/preview", async (ActorMovieRecalibrationTaskService service, CancellationToken token) =>
    Results.Ok(await service.PreviewAsync(token)));
app.MapPost("/api/actors/maintenance/recalibrate-movies/start", async (ActorMovieRecalibrationStartCommand command, ActorMovieRecalibrationTaskService service, CancellationToken token) =>
    Results.Ok(await service.StartAsync(command, token)));
app.MapGet("/api/actors/maintenance/recalibrate-movies/latest", async (ActorMovieRecalibrationTaskService service, CancellationToken token) =>
    Results.Ok(await service.GetLatestAsync(token)));
app.MapGet("/api/actors/maintenance/misclassified-custom/preview", async (ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.PreviewMisclassifiedCustomActorsAsync(bridgeUrl, token)));
app.MapGet("/api/actors/maintenance/health-audit/latest", async (ActorHealthAuditTaskService service, CancellationToken token) =>
    Results.Ok(await service.ReadLatestAsync(token)));
app.MapPost("/api/actors/maintenance/health-audit/run", async (ActorHealthAuditTaskService service, CancellationToken token) =>
    Results.Ok(await service.RunAuditAsync("Manual", token)));
app.MapPost("/api/actors/maintenance/record-task", async (ActorMaintenanceTaskRecordCommand command, ActorHealthAuditTaskService service, CancellationToken token) =>
    Results.Ok(new { taskId = await service.RecordManualFixAsync(command, token) }));
app.MapPost("/api/actors/demote-to-standard", async (ActorDemoteCommand command, ActorCatalogService catalog, CancellationToken token) =>
    Results.Ok(await catalog.DemoteToStandardAsync(command, token)));
app.MapGet("/api/actors/recommendations", async (long? movieId, int? limit, ActorCatalogService catalog) =>
    Results.Ok(await catalog.ReadRecommendationsAsync(movieId, limit ?? 80)));
app.MapPost("/api/actors/recommendations/adopt", async (ActorRecommendationAdoptCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.AdoptRecommendationsAsync(command)));
app.MapPost("/api/actors/recommendations/ignore", async (ActorRecommendationIgnoreCommand command, ActorCatalogService catalog) =>
    Results.Ok(await catalog.IgnoreRecommendationsAsync(command)));
app.MapDelete("/api/actors/recommendations/ignore", async (ActorCatalogService catalog) =>
    Results.Ok(await catalog.ClearIgnoredRecommendationsAsync()));
app.MapPost("/api/actors/recommendations/ai-filter", async (AiActorRecommendationFilterCommand command, AiMetadataService ai, CancellationToken token) =>
    Results.Ok(await ai.FilterActorRecommendationsAsync(command, token)));
app.MapPost("/api/actors/recommendations/ai-filter/start", async (AiActorRecommendationFilterCommand command, AiActorRecommendFilterTaskService service, CancellationToken token) =>
    Results.Ok(await service.StartFilterAsync(command, token)));
app.MapGet("/api/actors/recommendations/ai-filter/latest", async (AiActorRecommendFilterTaskService service, CancellationToken token) =>
    Results.Ok(await service.GetLatestResultAsync(token)));
app.MapPut("/api/videos/{movieId:long}/actors", async (long movieId, MovieActorsCommand command, ProductWriter writer) =>
    Results.Ok(await writer.SetMovieActorsAsync(movieId, command)));
app.MapPut("/api/videos/{movieId:long}/media-files/{mediaFileId:long}/primary", async (long movieId, long mediaFileId, ProductWriter writer) =>
    Results.Ok(await writer.SetPrimaryMediaFileAsync(movieId, mediaFileId)));
app.MapGet("/api/actors/repair-preview", async (ProductWriter writer) => Results.Ok(await writer.PreviewActorRepairAsync()));
app.MapPost("/api/actors/repair", async (ConfirmCommand command, ProductWriter writer) => Results.Ok(await writer.ApplyActorRepairAsync(command)));

app.MapGet("/api/videos/{movieId:long}/delete-preview", async (long movieId, ProductWriter writer) =>
    Results.Ok(await writer.PreviewDeleteMovieAsync(movieId)));
app.MapPost("/api/videos/{movieId:long}/delete", async (long movieId, ConfirmCommand command, ProductWriter writer, SafeDeleteWorkflowService safeDelete, VisualDuplicateService visual) => {
    MutationResult result = await writer.DeleteMovieAsync(movieId, command);
    safeDelete.ScheduleExternalDeletedMovieCleanup([movieId]);
    visual.NotifyMoviesDeleted([movieId]);
    return Results.Ok(result);
});

app.MapGet("/api/images/{movieId:long}/primary", async (long movieId, string? variant, string? source, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, ImageAssetService images, CancellationToken token) => {
    if (accessLock.IsEnabled
        && !tickets.Validate(context.Items["LMM.ResourceTicket"] as string ?? string.Empty, movieId, "image", "movie")
        && !accessLock.IsUnlocked(context)) return Results.Unauthorized();
    // Remote image callers use a short-lived, read-only ticket instead of a session header.
    ImageAssetContent? content = await images.ResolveMovieAsync(movieId, variant ?? "original", source, token);
    return content is null ? Results.NotFound() : CachedImageResult(context, content);
});

app.MapGet("/api/images/{movieId:long}/frame", async (long movieId, long? fileId, double? t, string? size, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, VisualDuplicateService visualDuplicates, CancellationToken token) => {
    if (accessLock.IsEnabled
        && !tickets.Validate(context.Items["LMM.ResourceTicket"] as string ?? string.Empty, movieId, "image", "movie")
        && !accessLock.IsUnlocked(context)) return Results.Unauthorized();
    if (await MovieHasCloudMediaFileAsync(movieId, token, fileId))
        return Results.Conflict(new { code = "CLOUD_MEDIA_READONLY", message = "网盘影片不执行后端抽帧，避免触发网盘风控。" });
    ImageAssetContent? content = await visualDuplicates.ResolveMediaFileFrameAsync(movieId, fileId ?? 0, t, size, token);
    return content is null ? Results.NotFound() : CachedImageResult(context, content);
});

app.MapGet("/api/videos/{movieId:long}/images", async (long movieId, ImageAssetService images, CancellationToken token) =>
    Results.Ok(await images.ReadMovieAssetsAsync(movieId, bridgeUrl, token)));
app.MapGet("/api/videos/{movieId:long}/images/status", async (long movieId, ImageAssetService images, CancellationToken token) =>
    Results.Ok(await images.ReadMovieStatusAsync(movieId, bridgeUrl, token)));

app.MapGet("/api/image-assets/{imageId:long}/content", async (long imageId, string? variant, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, ImageAssetService images, CancellationToken token) => {
    if (accessLock.IsEnabled
        && !tickets.Validate(context.Items["LMM.ResourceTicket"] as string ?? string.Empty, imageId, "image", "asset")
        && !accessLock.IsUnlocked(context)) return Results.Unauthorized();
    ImageAssetContent? content = await images.ResolveAssetAsync(imageId, variant, token);
    return content is null ? Results.NotFound() : CachedImageResult(context, content);
});

app.MapPut("/api/image-assets/{imageId:long}/lock", async (long imageId, ImageLockCommand command, ImageAssetService images, CancellationToken token) =>
    Results.Ok(await images.SetLockAsync(imageId, command.Locked, token)));

app.MapPost("/api/videos/{movieId:long}/images/crop-card", async (long movieId, ImageCropCommand command, ImageWorkflowService images, CancellationToken token) =>
    Results.Ok(await images.CropCardAsync(movieId, command, token)));
app.MapPost("/api/videos/{movieId:long}/images/{imageId:long}/set-display", async (long movieId, long imageId, ImageDisplaySelectionCommand command, ImageWorkflowService images, CancellationToken token) =>
    Results.Ok(await images.SetDisplayFromScreenshotAsync(movieId, imageId, command, token)));

app.MapGet("/api/videos/{movieId:long}/cover-crop", async (long movieId, CoverCropService crops, CancellationToken token) =>
    Results.Ok(await crops.ResolveAsync(movieId, token)));
app.MapGet("/api/videos/cover-crops", async (string? ids, CoverCropService crops, CancellationToken token) =>
{
    if (string.IsNullOrWhiteSpace(ids)) return Results.Ok(new Dictionary<long, CoverCropDto>());
    long[] movieIds = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => long.TryParse(value, out long id) ? id : 0)
        .Where(id => id > 0).Distinct().Take(200).ToArray();
    return Results.Ok(await crops.ResolveManyAsync(movieIds, token));
});
app.MapPut("/api/videos/{movieId:long}/cover-crop", async (long movieId, CoverCropUpdateCommand command, CoverCropService crops, CancellationToken token) =>
    Results.Ok(await crops.SetAsync(movieId, command, token)));

app.MapGet("/api/images/cache/cleanup-preview", async (ImageAssetService images, CancellationToken token) =>
    Results.Ok(await images.PreviewCacheCleanupAsync(token)));

app.MapPost("/api/images/cache/cleanup", async (ImageCacheCleanupCommand command, ImageAssetService images, CancellationToken token) =>
    Results.Ok(await images.CleanupCacheAsync(command.ConfirmationToken, token)));

app.MapPost("/api/images/cache/rebuild", async (ImageCacheTaskService tasks) =>
    Results.Ok(await tasks.EnqueueAsync()));

app.MapGet("/api/videos/{movieId:long}/nfo/export-preview", async (long movieId, MovieNfoExporter exporter, CancellationToken token) =>
    Results.Ok(await exporter.PreviewAsync(movieId, token)));
app.MapPost("/api/videos/{movieId:long}/nfo/export", async (long movieId, NfoConfirmCommand command, bool? separateWhenLocked, MovieNfoExporter exporter, CancellationToken token) =>
    Results.Ok(await exporter.ExportAsync(movieId, command.ConfirmationToken, separateWhenLocked ?? false, token)));
app.MapGet("/api/videos/{movieId:long}/nfo/import-preview", async (long movieId, NfoService nfo, CancellationToken token) =>
    Results.Ok(await nfo.PreviewImportAsync(movieId, token)));
app.MapPost("/api/videos/{movieId:long}/nfo/import", async (long movieId, NfoConfirmCommand command, NfoService nfo, CancellationToken token) =>
    Results.Ok(await nfo.ImportAsync(movieId, command.ConfirmationToken, token)));
app.MapGet("/api/videos/{movieId:long}/metadata-editor", async (long movieId, MovieMetadataEditorService editor, CancellationToken token) =>
    Results.Ok(await editor.ReadStateAsync(movieId, token)));
app.MapPut("/api/videos/{movieId:long}/metadata-editor", async (long movieId, MovieMetadataEditorSaveCommand command, MovieMetadataEditorService editor, CancellationToken token) =>
    Results.Ok(await editor.SaveAsync(movieId, command, token)));
app.MapPost("/api/videos/{movieId:long}/metadata-editor/parse-filename", async (long movieId, MovieMetadataEditorService editor, CancellationToken token) =>
    Results.Ok(await editor.ParseFromFilenameAsync(movieId, token)));
app.MapPost("/api/videos/{movieId:long}/metadata-editor/read-nfo", async (long movieId, MovieMetadataEditorService editor, CancellationToken token) =>
    Results.Ok(await editor.ReadFromNfoAsync(movieId, token)));
app.MapPost("/api/videos/{movieId:long}/metadata-editor/nfo-preview", async (long movieId, MovieMetadataEditorSaveCommand command, MovieMetadataEditorService editor, CancellationToken token) =>
    Results.Ok(await editor.RenderNfoPreviewAsync(movieId, command, token)));
app.MapGet("/api/settings/playback", async (PlaybackSettingsService playback, CancellationToken token) =>
    Results.Ok(await playback.ReadAsync(token)));
app.MapPut("/api/settings/playback", async (PlaybackSettingsDto command, PlaybackSettingsService playback, CancellationToken token) =>
    Results.Ok(await playback.SaveAsync(command, token)));
app.MapPut("/api/settings/playback/preferences", async (PlaybackSettingsDto command, PlaybackSettingsService playback, CancellationToken token) =>
    Results.Ok(await playback.SavePreferencesAsync(command, token)));

app.MapPost("/api/organizer/dry-run", async (OrganizerPlanCommand command, FileOrganizerService organizer, CancellationToken token) => {
    foreach (long movieId in command.MovieIds ?? [])
        if (await MovieHasCloudMediaFileAsync(movieId, token))
            return Results.Conflict(new { code = "CLOUD_MEDIA_READONLY", message = "网盘影片不支持文件整理/重命名/移动，请改用本地影片。" });
    return Results.Ok(await organizer.DryRunAsync(command, token));
});
app.MapPost("/api/organizer/ai-shorten", async (OrganizerAiShortenCommand command, FileOrganizerService organizer, CancellationToken token) =>
    Results.Ok(await organizer.EnrichAiShortenAsync(command, token)));
app.MapGet("/api/organizer/{taskId:long}/preview", async (long taskId, FileOrganizerService organizer, CancellationToken token) =>
    Results.Ok(await organizer.PreviewAsync(taskId, token)));
app.MapPost("/api/organizer/{taskId:long}/execute", async (long taskId, OrganizerExecuteCommand command, FileOrganizerService organizer, CancellationToken token) =>
    Results.Ok(await organizer.ExecuteConfirmedAsync(taskId, command, token)));
app.MapPost("/api/metadata/repair/dry-run", async (MetadataRepairScanCommand command, MetadataRepairWorkflow repair, CancellationToken token) =>
    Results.Ok(await repair.StartDryRunAsync(command, token)));
app.MapGet("/api/metadata/repair/{taskId:long}", async (long taskId, MetadataRepairWorkflow repair, CancellationToken token) =>
    Results.Ok(await repair.GetAsync(taskId, token)));
app.MapPost("/api/metadata/repair/{taskId:long}/execute", async (long taskId, MetadataRepairExecuteCommand command, MetadataRepairWorkflow repair, CancellationToken token) =>
    Results.Ok(await repair.ExecuteConfirmedAsync(taskId, command.ConfirmationToken, token)));
app.MapPost("/api/metadata/repair/{taskId:long}/cancel", async (long taskId, MetadataRepairWorkflow repair) =>
    Results.Ok(await repair.CancelAsync(taskId)));
app.MapPost("/api/metadata/sidecar-import/preview", async (SidecarImportOptionsCommand command, LocalSidecarImportService sidecar, CancellationToken token) =>
    Results.Ok(await sidecar.PreviewAsync(command, token)));
app.MapPost("/api/metadata/sidecar-import/execute", async (SidecarImportExecuteCommand command, LocalSidecarImportService sidecar, CancellationToken token) =>
    Results.Ok(await sidecar.ExecuteConfirmedAsync(command, token)));
app.MapGet("/api/metadata/sidecar-import/{taskId:long}", async (long taskId, LocalSidecarImportService sidecar, CancellationToken token) =>
    Results.Ok(await sidecar.GetStatusAsync(taskId, token)));
app.MapPost("/api/metadata/sidecar-import/{taskId:long}/cancel", async (long taskId, LocalSidecarImportService sidecar) =>
    Results.Ok(await sidecar.CancelAsync(taskId)));
app.MapPost("/api/metadata/web-enrich", async (WebEnrichRequest request, Crawl4AiWebEnrichService enrich, CancellationToken token) =>
    File.Exists(databasePath)
        ? Results.Ok(await enrich.EnqueueAsync(request.MovieIds ?? [], token, request.SkipAttempted == true))
        : Results.Problem($"找不到数据库：{databasePath}", statusCode: 503));
app.MapPost("/api/organizer/duplicates/preview-delete", async (DuplicateDeletePlanCommand command, DuplicateOrganizerWorkflowService organizer, CancellationToken token) =>
    Results.Ok(await organizer.PreviewAsync(command, token)));
app.MapPost("/api/organizer/duplicates/execute-delete", async (DuplicateDeleteExecuteRequest command, DuplicateOrganizerWorkflowService organizer, CancellationToken token) =>
    Results.Ok(await organizer.ExecuteAsync(command, token)));
app.MapPost("/api/duplicates/rename-kept", async (RenameKeptDuplicateCommand command, ProductWriter writer, VisualDuplicateService visual, CancellationToken token) => {
    if (await MovieHasCloudMediaFileAsync(command.MovieId, token, command.MediaFileId))
        return Results.Conflict(new { code = "CLOUD_MEDIA_READONLY", message = "网盘影片不支持重命名/移动，请改用本地影片。" });
    RenameKeptDuplicateResultDto result = await writer.RenameKeptDuplicateAsync(command, token);
    if (result.Changed) {
        visual.UpdateRenamedItem(command.MovieId, command.MediaFileId, result.Title, result.FileName, result.FilePath);
    }
    return Results.Ok(result);
});

if (Environment.GetEnvironmentVariable("LMM_VALIDATION_DIAGNOSTICS") == "1")
{
    app.MapPost("/api/validation/runtime-snapshot", (bool? fullGc, bool? clearSqlitePools, bool? includeNativeHeap, ProviderManager providers, JavBusProvider javBus) =>
        Results.Ok(BridgeRuntimeDiagnostics.Capture(fullGc == true, clearSqlitePools == true, includeNativeHeap == true, providers, javBus)));
    app.MapGet("/api/validation/ai/models", (AiModelRegistry registry, AiModelSessionManager sessions, AiInferenceQueue queue) =>
        Results.Ok(new {
            registry.ModelRoot,
            Models = registry.Models.Select(model => {
                string path = registry.GetRequiredPath(model.Id);
                var file = new FileInfo(path);
                return new { model.Id, model.Version, Path = path, Exists = file.Exists, Size = file.Exists ? file.Length : 0 };
            }),
            sessions.CreatedSessionCount,
            sessions.ActiveSessionCount,
            queue.ExecutionCount,
            queue.ActiveCount,
            queue.MaximumObservedConcurrency,
        }));
    app.MapPost("/api/validation/ai/face-detect", async (AiFaceValidationCommand command, IFaceDetectionService faces,
        AiModelSessionManager sessions, AiInferenceQueue queue, CancellationToken token) => {
        string[] paths = command.ImagePaths?.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        if (paths.Length == 0 || paths.Length > 16) return Results.BadRequest("Provide between one and sixteen test images.");
        if (paths.Any(path => !path.StartsWith("/data/", StringComparison.Ordinal) && !path.StartsWith("/cache/", StringComparison.Ordinal)))
            return Results.BadRequest("AI validation images must be under /data or /cache.");
        if (paths.Any(path => !File.Exists(path))) return Results.NotFound("One or more AI validation images do not exist.");
        FaceDetectionResult[] results = await Task.WhenAll(paths.Select(path => faces.DetectAsync(path, token)));
        return Results.Ok(new {
            Results = results.Select((result, index) => new { Image = Path.GetFileName(paths[index]), result.ModelVersion, result.Faces }),
            sessions.CreatedSessionCount,
            sessions.ActiveSessionCount,
            queue.ExecutionCount,
            queue.ActiveCount,
            queue.MaximumObservedConcurrency,
        });
    });
}

app.MapGet("/api/actors/{actorId:long}/image", async (long actorId, string? variant, HttpContext context, ResourceAccessTicketService tickets, AccessLockService accessLock, ImageAssetService images, CancellationToken token) => {
    if (accessLock.IsEnabled
        && !tickets.Validate(context.Items["LMM.ResourceTicket"] as string ?? string.Empty, actorId, "image", "actor")
        && !accessLock.IsUnlocked(context)) return Results.Unauthorized();
    ImageAssetContent? content = await images.ResolveActorAsync(actorId, variant, token);
    return content is null ? Results.NotFound() : CachedImageResult(context, content);
});

app.MapPost("/api/actors/{actorId:long}/image/replace", async (long actorId, ImageReplaceCommand command, ImageWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.ReplaceActorAvatarAsync(actorId, command.Path, token,
        command.CropX, command.CropY, command.CropWidth, command.CropHeight)));

app.MapPost("/api/actors/{actorId:long}/image/upload", async (long actorId, HttpRequest request, ImageWorkflowService service, CancellationToken token) => {
    IHttpMaxRequestBodySizeFeature? requestSize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (requestSize is { IsReadOnly: false }) requestSize.MaxRequestBodySize = 65L * 1024 * 1024;
    if (!request.HasFormContentType) return Results.BadRequest("必须使用 multipart/form-data。");
    IFormCollection form = await request.ReadFormAsync(token);
    IFormFile? file = form.Files.GetFile("file");
    if (file is null) return Results.BadRequest("图片文件缺失。");
    static double? ParseOptionalCrop(IFormCollection fields, string key) =>
        double.TryParse(fields[key].FirstOrDefault(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed)
            ? parsed : null;
    await using StagedImageUpload staged = await ImageUploadStaging.StageAsync(file, token);
    return Results.Ok(await service.ReplaceActorAvatarAsync(actorId, staged.Path, token,
        ParseOptionalCrop(form, "cropX"),
        ParseOptionalCrop(form, "cropY"),
        ParseOptionalCrop(form, "cropWidth"),
        ParseOptionalCrop(form, "cropHeight")));
}).DisableAntiforgery();

app.MapPost("/api/actors/{actorId:long}/image/from-movie", async (long actorId, ActorAvatarFromMovieCommand command, ImageWorkflowService service, CancellationToken token) =>
    Results.Ok(await service.SetActorAvatarFromMovieAsync(actorId, command.MovieId, token,
        command.CropX, command.CropY, command.CropWidth, command.CropHeight)));

app.MapGet("/api/actors/{actorId:long}", async (long actorId) => {
    if (!File.Exists(databasePath)) return Results.NotFound();
    ActorDetailDto? actor = await ProductReader.ReadActorAsync(databasePath, actorId);
    return actor is null ? Results.NotFound() : Results.Ok(actor);
});

app.MapGet("/api/videos/{dataId:long}/play-source", async (long dataId, FnosPathSelectionService fnosPaths,
    RemoteMediaStreamService remoteStream, ResourceAccessTicketService tickets, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    await using var connection = await OpenReadOnlyAsync(databasePath);
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.Id,COALESCE(f.FilePath,''),COALESCE(l.StorageType,'local')
          FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
         WHERE f.MovieId=$id AND f.IsPrimary=1 AND f.MediaType='Video' LIMIT 1
        """;
    command.Parameters.AddWithValueSafe("$id", dataId);
    await using var sourceReader = await command.ExecuteReaderAsync(token);
    if (!await sourceReader.ReadAsync(token)) return Results.NotFound(new { message = "影片没有可播放的主文件。" });
    long mediaFileId = sourceReader.GetInt64(0);
    string path = sourceReader.GetString(1);
    bool remoteCloud = CloudLibraryPolicy.ParseStorageType(sourceReader.GetString(2)) == MediaLibraryStorageType.RemoteCloud;
    if (remoteCloud) return await RemotePlaySourceAsync(mediaFileId, path, remoteStream, tickets, token);
    if (!File.Exists(path)) return Results.NotFound(new { message = "影片没有可播放的主文件。" });
    if (!IsVideoFile(path)) return Results.BadRequest(new { message = "该记录不是可播放的影片文件。" });
    bool remotePlayback = !OperatingSystem.IsWindows() || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LMM_PUBLIC_SERVER_ORIGIN"));
    return remotePlayback
        ? Results.Ok(new PlaybackSourceDto("HttpStream", Url: $"/api/videos/{dataId}/stream", MediaFileId: mediaFileId, Extension: Path.GetExtension(path), FnosHostPath: fnosPaths.ResolveHostMediaPath(path)))
        : Results.Ok(new PlaybackSourceDto("LocalFile", Path: path, MediaFileId: mediaFileId, Extension: Path.GetExtension(path)));
});

static async Task<IResult> RemotePlaySourceAsync(long mediaFileId, string path, RemoteMediaStreamService remoteStream,
    ResourceAccessTicketService tickets, CancellationToken token)
{
    try {
        // Resolve DB target only (avoid pre-fetching signed cloud URL here so the subsequent
        // /api/media/{id}/stream request does not double-hit 115 /api/fs/get).
        _ = await remoteStream.ResolveAsync(mediaFileId, token);
        ResourceAccessTicket ticket = tickets.Issue(mediaFileId, "stream", TimeSpan.FromHours(6), "video");
        return Results.Ok(new PlaybackSourceDto("HttpStream",
            Url: $"/api/media/{mediaFileId}/stream?ticket={Uri.EscapeDataString(ticket.Token)}",
            MediaFileId: mediaFileId, Extension: Path.GetExtension(path)));
    } catch (RemoteFileMissingException error) {
        return Results.Json(new { code = error.Code, message = error.Message }, statusCode: StatusCodes.Status404NotFound);
    } catch (KeyNotFoundException) {
        return Results.Json(new { code = "CLOUD_FILE_MISSING", message = "云端文件已不存在或路径已变更。" }, statusCode: StatusCodes.Status404NotFound);
    } catch (RemoteRateLimitException error) {
        return Results.Json(new { code = "CLOUD_RATE_LIMITED", message = error.Message }, statusCode: error.HttpStatusCodeValue);
    } catch (HttpRequestException) {
        return Results.Json(new { code = "CLOUD_LINK_UNAVAILABLE", message = "获取远程网盘播放链接失败，请检查远程连接或稍后重试。" }, statusCode: StatusCodes.Status502BadGateway);
    }
}

// File-specific playback is additive: the movie-level endpoints above remain
// the compatibility path for single-file playback. The selected MediaFile is
// always checked against the movie before a local path or stream URL is issued.
app.MapGet("/api/videos/{dataId:long}/media-files/{mediaFileId:long}/play-source", async (long dataId, long mediaFileId, FnosPathSelectionService fnosPaths,
    RemoteMediaStreamService remoteStream, ResourceAccessTicketService tickets, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    await using var connection = await OpenReadOnlyAsync(databasePath);
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.Id,COALESCE(f.FilePath,''),COALESCE(l.StorageType,'local')
          FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
         WHERE f.Id=$file AND f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' LIMIT 1
        """;
    command.Parameters.AddWithValueSafe("$file", mediaFileId);
    command.Parameters.AddWithValueSafe("$movie", dataId);
    await using var sourceReader = await command.ExecuteReaderAsync(token);
    if (!await sourceReader.ReadAsync(token)) return Results.NotFound(new { message = "影片没有可播放的选中文件。" });
    long selectedFileId = sourceReader.GetInt64(0);
    string path = sourceReader.GetString(1);
    bool remoteCloud = CloudLibraryPolicy.ParseStorageType(sourceReader.GetString(2)) == MediaLibraryStorageType.RemoteCloud;
    if (remoteCloud) return await RemotePlaySourceAsync(selectedFileId, path, remoteStream, tickets, token);
    if (!File.Exists(path)) return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "选中的影片文件不存在。" });
    if (!IsVideoFile(path)) return Results.BadRequest(new { message = "该记录不是可播放的影片文件。" });
    bool remotePlayback = !OperatingSystem.IsWindows() || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LMM_PUBLIC_SERVER_ORIGIN"));
    return remotePlayback
        ? Results.Ok(new PlaybackSourceDto("HttpStream", Url: $"/api/videos/{dataId}/media-files/{selectedFileId}/stream", MediaFileId: selectedFileId, Extension: Path.GetExtension(path), FnosHostPath: fnosPaths.ResolveHostMediaPath(path)))
        : Results.Ok(new PlaybackSourceDto("LocalFile", Path: path, MediaFileId: selectedFileId, Extension: Path.GetExtension(path)));
});

async Task<IResult> HandlePrimaryVideoStreamAsync(long dataId, HttpContext context, ResourceAccessTicketService tickets, CompatVideoStreamService compatStream)
{
    string suppliedTicket = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    if (!tickets.Validate(suppliedTicket, dataId, "stream"))
        return Results.Unauthorized();
    string? path;
    string contentType;
    if (tickets.TryGetStreamFile(suppliedTicket, dataId, out string cachedPath, out string cachedContentType)) {
        path = cachedPath;
        contentType = cachedContentType;
    } else {
        if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
        using (SqlitePriority.EnterForeground()) {
            await using var connection = await OpenReadOnlyAsync(databasePath);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(FilePath, '') FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video' LIMIT 1";
            command.Parameters.AddWithValueSafe("$id", dataId);
            path = (await command.ExecuteScalarAsync(context.RequestAborted))?.ToString();
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "影片没有可播放的主文件。" });
        if (!IsVideoFile(path)) return Results.BadRequest(new { message = "该记录不是可播放的影片文件。" });
        contentType = VideoContentType(path);
        tickets.SetStreamFile(suppliedTicket, dataId, path, contentType);
    }
    return await HandleVideoStreamResultAsync(context, tickets, dataId, suppliedTicket, path, contentType, compatStream);
}

app.MapMethods("/api/videos/{dataId:long}/stream", new[] { "GET", "HEAD" }, HandlePrimaryVideoStreamAsync);
app.MapMethods("/api/videos/{dataId:long}/stream/{fileName}", new[] { "GET", "HEAD" }, (long dataId, string fileName, HttpContext context, ResourceAccessTicketService tickets, CompatVideoStreamService compatStream) =>
    HandlePrimaryVideoStreamAsync(dataId, context, tickets, compatStream));

async Task<IResult> HandleSelectedVideoStreamAsync(long dataId, long mediaFileId, HttpContext context, ResourceAccessTicketService tickets, CompatVideoStreamService compatStream, RemoteMediaStreamService remoteStream)
{
    string suppliedTicket = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    if (!tickets.Validate(suppliedTicket, mediaFileId, "stream")) return Results.Unauthorized();
    string? path;
    string contentType;
    if (tickets.TryGetStreamFile(suppliedTicket, mediaFileId, out string cachedPath, out string cachedContentType)) {
        path = cachedPath;
        contentType = cachedContentType;
    } else {
        if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
        string storageRaw;
        using (SqlitePriority.EnterForeground()) {
            await using var connection = await OpenReadOnlyAsync(databasePath);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COALESCE(FilePath,''),COALESCE(l.StorageType,'local')
                  FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
                 WHERE f.Id=$file AND f.MovieId=$movie AND f.MediaType='Video' AND COALESCE(f.ExistsState,'')<>'Missing' LIMIT 1
                """;
            command.Parameters.AddWithValueSafe("$file", mediaFileId);
            command.Parameters.AddWithValueSafe("$movie", dataId);
            await using var reader = await command.ExecuteReaderAsync(context.RequestAborted);
            if (!await reader.ReadAsync(context.RequestAborted)) return Results.NotFound(new { message = "影片没有可播放的选中文件。" });
            path = reader.GetString(0);
            storageRaw = reader.GetString(1);
        }
        if (CloudLibraryPolicy.ParseStorageType(storageRaw) == MediaLibraryStorageType.RemoteCloud) {
            try {
                await remoteStream.StreamAsync(context, mediaFileId, context.Request.Headers.Range.ToString(), context.RequestAborted);
                return Results.Empty;
            } catch (RemoteFileMissingException error) {
                return Results.Json(new { code = error.Code, message = error.Message }, statusCode: StatusCodes.Status404NotFound);
            } catch (KeyNotFoundException) {
                return Results.Json(new { code = "CLOUD_FILE_MISSING", message = "云端文件已不存在或路径已变更。" }, statusCode: StatusCodes.Status404NotFound);
            } catch (HttpRequestException error) {
                return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "选中的影片文件不存在。" });
        if (!IsVideoFile(path)) return Results.BadRequest(new { message = "该记录不是可播放的影片文件。" });
        contentType = VideoContentType(path);
        tickets.SetStreamFile(suppliedTicket, mediaFileId, path, contentType);
    }
    return await HandleVideoStreamResultAsync(context, tickets, mediaFileId, suppliedTicket, path, contentType, compatStream);
}

app.MapMethods("/api/videos/{dataId:long}/media-files/{mediaFileId:long}/stream", new[] { "GET", "HEAD" }, HandleSelectedVideoStreamAsync);
app.MapMethods("/api/videos/{dataId:long}/media-files/{mediaFileId:long}/stream/{fileName}", new[] { "GET", "HEAD" }, (long dataId, long mediaFileId, string fileName, HttpContext context, ResourceAccessTicketService tickets, CompatVideoStreamService compatStream, RemoteMediaStreamService remoteStream) =>
    HandleSelectedVideoStreamAsync(dataId, mediaFileId, context, tickets, compatStream, remoteStream));

static async Task<IResult> HandleVideoStreamResultAsync(
    HttpContext context,
    ResourceAccessTicketService tickets,
    long resourceId,
    string suppliedTicket,
    string path,
    string contentType,
    CompatVideoStreamService compatStream)
{
    FileInfo streamFile = new(path);
    if (!streamFile.Exists) return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "选中的影片文件不存在。" });
    if (HttpMethods.IsGet(context.Request.Method)) {
        context.Response.OnStarting(() => {
            if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status206PartialContent)
                tickets.MarkStreamRequested(suppliedTicket, resourceId);
            return Task.CompletedTask;
        });
    }
    bool compatMode = string.Equals(context.Request.Query["compat"].FirstOrDefault(), "1", StringComparison.Ordinal);
    if (compatMode) {
        if (HttpMethods.IsHead(context.Request.Method)) {
            string? ffmpegPath = await compatStream.ResolveExecutableAsync(context.RequestAborted);
            if (ffmpegPath is null)
                return Results.Json(new { code = "FFMPEG_NOT_FOUND", message = "未检测到 FFmpeg，请先在「设置 → 插件」安装 FFmpeg 后再开启防抖兼容模式。" }, statusCode: StatusCodes.Status422UnprocessableEntity);
            context.Response.ContentType = "video/mp4";
            context.Response.Headers["X-LMM-Playback-Mode"] = "compat-transcode";
            return Results.Ok();
        }
        double startSeconds = double.TryParse(context.Request.Query["start"].FirstOrDefault(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedStart)
            ? parsedStart : 0d;
        await compatStream.StreamAsync(context, suppliedTicket, path, startSeconds, context.RequestAborted);
        return Results.Empty;
    }
    string ext = Path.GetExtension(path).ToLowerInvariant();
    if (ext is ".iso" or ".rmvb" or ".vob" or ".m2ts" or ".ts") {
        context.Response.Headers.ContentDisposition = $"inline; filename=\"video{ext}\"";
    }
    return Results.File(path, contentType, lastModified: streamFile.LastWriteTimeUtc,
        entityTag: new EntityTagHeaderValue($"\"lmm-s-{streamFile.Length:x}-{streamFile.LastWriteTimeUtc.Ticks:x}\""),
        enableRangeProcessing: true);
}

app.MapMethods("/api/videos/{dataId:long}/stream/hls/{asset}", new[] { "GET", "HEAD" }, async (long dataId, string asset, string? mode, int? deinterlace, HttpContext context, ResourceAccessTicketService tickets, AdaptivePlaybackHlsService adaptiveHls) =>
    await HandleVideoHlsAssetAsync(dataId, null, asset, mode, (deinterlace ?? 0) == 1, context, tickets, adaptiveHls));

app.MapMethods("/api/videos/{dataId:long}/media-files/{mediaFileId:long}/stream/hls/{asset}", new[] { "GET", "HEAD" }, async (long dataId, long mediaFileId, string asset, string? mode, int? deinterlace, HttpContext context, ResourceAccessTicketService tickets, AdaptivePlaybackHlsService adaptiveHls) =>
    await HandleVideoHlsAssetAsync(dataId, mediaFileId, asset, mode, (deinterlace ?? 0) == 1, context, tickets, adaptiveHls));

async Task<IResult> HandleVideoHlsAssetAsync(
    long movieId,
    long? mediaFileId,
    string asset,
    string? mode,
    bool forceDeinterlace,
    HttpContext context,
    ResourceAccessTicketService tickets,
    AdaptivePlaybackHlsService adaptiveHls)
{
    long resourceId = mediaFileId ?? movieId;
    string suppliedTicket = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    if (!tickets.Validate(suppliedTicket, resourceId, "stream"))
        return Results.Unauthorized();

    string? path;
    if (tickets.TryGetStreamFile(suppliedTicket, resourceId, out string cachedPath, out _)) {
        path = cachedPath;
    } else {
        if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
        using (SqlitePriority.EnterForeground()) {
            await using var connection = await OpenReadOnlyAsync(databasePath);
            await using var command = connection.CreateCommand();
            if (mediaFileId is long selectedId) {
                command.CommandText = "SELECT COALESCE(FilePath, '') FROM MediaFiles WHERE Id=$file AND MovieId=$movie AND MediaType='Video' AND ExistsState<>'Missing' LIMIT 1";
                command.Parameters.AddWithValueSafe("$file", selectedId);
                command.Parameters.AddWithValueSafe("$movie", movieId);
            } else {
                command.CommandText = "SELECT COALESCE(FilePath, '') FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video' LIMIT 1";
                command.Parameters.AddWithValueSafe("$id", movieId);
            }
            path = (await command.ExecuteScalarAsync(context.RequestAborted))?.ToString();
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "影片没有可播放的视频文件。" });
        if (!IsVideoFile(path))
            return Results.BadRequest(new { message = "该记录不是可播放的影片文件。" });
        tickets.SetStreamFile(suppliedTicket, resourceId, path, VideoContentType(path));
    }

    if (!File.Exists(path))
        return Results.NotFound(new { code = "LOCAL_FILE_MISSING", message = "选中的影片文件不存在。" });
    if (HttpMethods.IsGet(context.Request.Method)) {
        context.Response.OnStarting(() => {
            if (context.Response.StatusCode == StatusCodes.Status200OK)
                tickets.MarkStreamRequested(suppliedTicket, resourceId);
            return Task.CompletedTask;
        });
    }

    await adaptiveHls.ServeHlsAssetAsync(context, suppliedTicket, path, asset, mode, forceDeinterlace, context.RequestAborted);
    return Results.Empty;
}

app.MapGet("/api/videos/{movieId:long}/seek-preview", async (long movieId, long? mediaFileId, double? duration, SeekPreviewService seekPreviews, CancellationToken token) =>
    Results.Ok(await seekPreviews.GetOrStartAsync(movieId, mediaFileId, token, duration)));

app.MapGet("/api/videos/{movieId:long}/seek-preview/image", async (long movieId, long? mediaFileId, HttpContext context, ResourceAccessTicketService tickets, SeekPreviewService seekPreviews, CancellationToken token) => {
    string suppliedTicket = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    if (!tickets.Validate(suppliedTicket, movieId, "image", "seek-preview"))
        return Results.Unauthorized();
    SeekPreviewSpriteFile? sprite = await seekPreviews.ReadSpriteFileAsync(movieId, mediaFileId, token);
    if (sprite is null || !File.Exists(sprite.Path))
        return Results.NotFound();
    context.Response.Headers.CacheControl = "private, max-age=3600";
    return Results.File(sprite.Path, sprite.ContentType, enableRangeProcessing: true);
});

app.MapGet("/api/videos/{movieId:long}/subtitles", async (long movieId, long? mediaFileId, VideoSubtitleService subtitles, CancellationToken token) =>
    Results.Ok(await subtitles.ListAsync(movieId, mediaFileId, token)));

app.MapPost("/api/videos/{movieId:long}/subtitles", async (long movieId, long? mediaFileId, HttpRequest request, VideoSubtitleService subtitles, CancellationToken token) => {
    IHttpMaxRequestBodySizeFeature? requestSize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (requestSize is { IsReadOnly: false }) requestSize.MaxRequestBodySize = 11L * 1024 * 1024;
    if (!request.HasFormContentType) return Results.BadRequest(new { message = "必须使用 multipart/form-data。" });
    IFormFile? file = (await request.ReadFormAsync(token)).Files.GetFile("file");
    if (file is null) return Results.BadRequest(new { message = "字幕文件缺失。" });
    await using Stream stream = file.OpenReadStream();
    return Results.Ok(await subtitles.UploadManagedSubtitleAsync(movieId, mediaFileId, file.FileName, stream, file.Length, token));
}).DisableAntiforgery();

app.MapDelete("/api/videos/{movieId:long}/subtitles/{fileName}", async (long movieId, string fileName, long? mediaFileId, VideoSubtitleService subtitles, CancellationToken token) =>
    Results.Ok(await subtitles.DeleteManagedSubtitleAsync(movieId, mediaFileId, fileName, token)));

app.MapGet("/api/videos/{movieId:long}/subtitles/{index:int}/content", async (long movieId, int index, long? mediaFileId, double? offset, HttpContext context, ResourceAccessTicketService tickets, VideoSubtitleService subtitles, CancellationToken token) => {
    string suppliedTicket = context.Items["LMM.ResourceTicket"] as string ?? string.Empty;
    if (!tickets.Validate(suppliedTicket, movieId, "subtitle", "subtitle"))
        return Results.Unauthorized();
    string? vtt = await subtitles.ReadWebVttContentAsync(movieId, mediaFileId, index, offset ?? 0d, token);
    if (vtt is null)
        return Results.NotFound();
    context.Response.Headers.CacheControl = "private, max-age=300";
    return Results.Text(vtt, "text/vtt; charset=utf-8");
});

app.MapPost("/api/system/shutdown", (HttpContext context, IHostApplicationLifetime lifetime) => {
    // Strictly local desktop managed Bridge graceful shutdown (requires exact X-LMM-Session on loopback).
    if (remoteLanMode || string.IsNullOrWhiteSpace(sessionToken))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (!context.Request.Headers.TryGetValue("X-LMM-Session", out var supplied) || supplied != sessionToken)
        return Results.Unauthorized();
    _ = Task.Run(async () => { await Task.Delay(50); lifetime.StopApplication(); });
    return Results.Ok(new { status = "stopping" });
});

app.MapGet("/api/videos/{dataId:long}/stream-ticket", async (long dataId, ResourceAccessTicketService tickets, AdaptivePlaybackHlsService adaptiveHls, CancellationToken token) => {
    var ticket = tickets.Issue(dataId);
    string? path = null;
    if (File.Exists(databasePath)) {
        try {
            await using var connection = await OpenReadOnlyAsync(databasePath);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(FilePath, '') FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video' LIMIT 1";
            command.Parameters.AddWithValueSafe("$id", dataId);
            path = (await command.ExecuteScalarAsync(token))?.ToString();
            if (!string.IsNullOrWhiteSpace(path) && IsVideoFile(path) && File.Exists(path))
                tickets.SetStreamFile(ticket.Token, dataId, path, VideoContentType(path));
        } catch { /* fallback to lookup on /stream */ }
    }
    PlaybackPlanDto plan = new("direct", 0, null, false, true);
    if (!string.IsNullOrWhiteSpace(path) && IsVideoFile(path) && File.Exists(path)) {
        try { plan = await adaptiveHls.ProbePlaybackPlanAsync(path, token); } catch { }
    }
    string escapedTicket = Uri.EscapeDataString(ticket.Token);
    string hlsBase = $"/api/videos/{dataId}/stream/hls/index.m3u8";
    string streamBase = BuildStreamEndpointPath($"/api/videos/{dataId}/stream", path);
    return Results.Ok(new {
        token = ticket.Token,
        expiresAt = ticket.ExpiresAt,
        url = $"{streamBase}?ticket={escapedTicket}",
        playbackMode = plan.Mode,
        hlsUrl = plan.Mode != "direct" ? $"{hlsBase}?ticket={escapedTicket}" : null,
        transcodeHlsUrl = $"{hlsBase}?ticket={escapedTicket}&mode=transcode",
        durationSeconds = plan.DurationSeconds,
        repairReason = plan.RepairReason,
    });
});
app.MapGet("/api/videos/{dataId:long}/media-files/{mediaFileId:long}/stream-ticket", async (long dataId, long mediaFileId, ResourceAccessTicketService tickets, AdaptivePlaybackHlsService adaptiveHls, CancellationToken token) => {
    if (!File.Exists(databasePath)) return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);
    await using var connection = await OpenReadOnlyAsync(databasePath);
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(FilePath, '') FROM MediaFiles WHERE Id=$file AND MovieId=$movie AND MediaType='Video' AND ExistsState<>'Missing' LIMIT 1";
    command.Parameters.AddWithValueSafe("$file", mediaFileId);
    command.Parameters.AddWithValueSafe("$movie", dataId);
    object? rawPath = await command.ExecuteScalarAsync(token);
    if (rawPath is null or DBNull) return Results.NotFound("选中的影片文件不存在。");
    string path = rawPath.ToString() ?? "";
    var ticket = tickets.Issue(mediaFileId);
    if (!string.IsNullOrWhiteSpace(path) && IsVideoFile(path) && File.Exists(path))
        tickets.SetStreamFile(ticket.Token, mediaFileId, path, VideoContentType(path));
    PlaybackPlanDto plan = new("direct", 0, null, false, true);
    if (!string.IsNullOrWhiteSpace(path) && IsVideoFile(path) && File.Exists(path)) {
        try { plan = await adaptiveHls.ProbePlaybackPlanAsync(path, token); } catch { }
    }
    string escapedTicket = Uri.EscapeDataString(ticket.Token);
    string hlsBase = $"/api/videos/{dataId}/media-files/{mediaFileId}/stream/hls/index.m3u8";
    string streamBase = BuildStreamEndpointPath($"/api/videos/{dataId}/media-files/{mediaFileId}/stream", path);
    return Results.Ok(new {
        token = ticket.Token,
        expiresAt = ticket.ExpiresAt,
        url = $"{streamBase}?ticket={escapedTicket}",
        playbackMode = plan.Mode,
        hlsUrl = plan.Mode != "direct" ? $"{hlsBase}?ticket={escapedTicket}" : null,
        transcodeHlsUrl = $"{hlsBase}?ticket={escapedTicket}&mode=transcode",
        durationSeconds = plan.DurationSeconds,
        repairReason = plan.RepairReason,
    });
});
app.MapPost("/api/videos/stream-ticket-state", (StreamTicketStateCommand command, ResourceAccessTicketService tickets) =>
    Results.Ok(new { requested = tickets.WasStreamRequested(command.Token, command.ResourceId) }));
app.MapGet("/api/resources/{resourceType}/{resourceId:long}/image-ticket", ImageTicketHttp.IssueAsync);
app.MapPost("/api/resources/movie/image-tickets", (ImageTicketBatchCommand command, ResourceAccessTicketService tickets) => {
    long[] ids = (command.Ids ?? []).Where(id => id > 0).Distinct().Take(96).ToArray();
    var result = new Dictionary<long, object>(ids.Length);
    foreach (long id in ids) {
        ResourceAccessTicket ticket = tickets.Issue(id, "image", ResourceAccessTicketService.DefaultImageLifetime, resourceType: "movie");
        result[id] = new { token = ticket.Token, expiresAt = ticket.ExpiresAt };
    }
    return Results.Ok(result);
});
app.MapPost("/api/resources/actor/image-tickets", async (ImageTicketBatchCommand command, ResourceAccessTicketService tickets, ImageAssetService images, CancellationToken token) => {
    long[] ids = (command.Ids ?? []).Where(id => id > 0).Distinct().Take(96).ToArray();
    HashSet<long> withImage = await images.FindActorIdsWithImagesAsync(ids, token);
    var result = new Dictionary<long, object>(ids.Length);
    foreach (long id in ids) {
        if (!withImage.Contains(id)) {
            result[id] = new { hasImage = false };
            continue;
        }
        ResourceAccessTicket ticket = tickets.Issue(id, "image", ResourceAccessTicketService.DefaultImageLifetime, resourceType: "actor");
        result[id] = new { token = ticket.Token, expiresAt = ticket.ExpiresAt, hasImage = true };
    }
    return Results.Ok(result);
});
app.MapPost("/api/resources/asset/image-tickets", (ImageTicketBatchCommand command, ResourceAccessTicketService tickets) => {
    long[] ids = (command.Ids ?? []).Where(id => id > 0).Distinct().Take(96).ToArray();
    var result = new Dictionary<long, object>(ids.Length);
    foreach (long id in ids) {
        ResourceAccessTicket ticket = tickets.Issue(id, "image", ResourceAccessTicketService.DefaultImageLifetime, resourceType: "asset");
        result[id] = new { token = ticket.Token, expiresAt = ticket.ExpiresAt };
    }
    return Results.Ok(result);
});

app.MapPost("/api/videos/{dataId:long}/playback-record", async (long dataId, PlaybackRecordCommand command, ProductWriter writer) => {
    await writer.RecordPlaybackAsync(dataId, command.MediaFileId, command.PlayerName, command.StartedAt, command.EndedAt);
    return Results.Ok(new { recorded = true });
});
app.MapPut("/api/videos/{dataId:long}/playback-position", async (long dataId, PlaybackPositionCommand command, ProductWriter writer) => {
    await writer.SavePlaybackPositionAsync(dataId, command.PositionSeconds);
    return Results.Ok(new { saved = true });
});

app.MapPost("/api/videos/{dataId:long}/play", async (long dataId, ProductWriter writer, PlaybackSettingsService playback) => {
    if (!OperatingSystem.IsWindows()) return Results.Problem("PlatformNotSupported: Windows 播放器只能由 Windows Desktop 启动。", statusCode: StatusCodes.Status501NotImplemented);
    if (!File.Exists(databasePath))
        return Results.Problem($"找不到数据库：{databasePath}", statusCode: 503);

    await using var connection = await OpenReadOnlyAsync(databasePath);
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT Id,COALESCE(FilePath, '') FROM MediaFiles WHERE MovieId=$id AND IsPrimary=1 AND MediaType='Video' LIMIT 1";
    command.Parameters.AddWithValueSafe("$id", dataId);
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) return Results.NotFound("影片没有可播放的主文件。");
    long mediaFileId = reader.GetInt64(0);
    string path = reader.GetString(1);
    if (!File.Exists(path))
        return Results.NotFound($"影片文件不存在：{path}");
    if (!IsVideoFile(path))
        return Results.BadRequest($"该记录不是可播放的影片文件：{path}");

    string? configuredPlayer = (await playback.ReadAsync()).PlayerPath;
    DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    if (string.IsNullOrWhiteSpace(configuredPlayer) || !File.Exists(configuredPlayer)) {
        try {
            // Shell launches may not return a process handle even when Windows has opened the default player.
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return Results.Ok(new { started = true, path, trackingWritten = false, trackingMode = "system-default" });
        } catch (Exception error) {
            Console.Error.WriteLine($"System-default playback launch failed: {error}");
            return Results.Problem("系统默认播放器未能启动。", statusCode: 502);
        }
    }

    var startInfo = new ProcessStartInfo { FileName = configuredPlayer, UseShellExecute = false };
    startInfo.ArgumentList.Add(path);
    Process? player;
    try {
        player = Process.Start(startInfo);
    } catch (Exception error) {
        Console.Error.WriteLine($"Configured-player launch failed: {error}");
        return Results.Problem("播放器未能启动。", statusCode: 502);
    }
    if (player is null) return Results.Problem("播放器未能启动。", statusCode: 502);
    _ = Task.Run(async () => {
        try {
            await player.WaitForExitAsync();
            if (player.ExitCode == 0)
                await writer.RecordPlaybackAsync(dataId, mediaFileId, Path.GetFileName(startInfo.FileName), startedAt, DateTimeOffset.UtcNow);
        } catch (Exception error) { Console.Error.WriteLine($"Playback tracking failed: {error}"); }
        finally { player.Dispose(); }
    });
    return Results.Ok(new { started = true, path, trackingWritten = false, trackingMode = "on-normal-exit" });
});

Console.WriteLine($"Local Media Manager Bridge: {listenUrl} (public origin: {bridgeUrl})");
Console.WriteLine($"Database (read/write via authenticated commands): {databasePath}");
// Warm the first-read search path in the background. Container and desktop
// restarts otherwise make the first user search pay JIT, schema and cold page
// cache costs (~1.2 s observed on the NAS). This reads only.
_ = Task.Run(async () => {
    try {
        await Task.Delay(750);
        await ProductReader.SearchAsync(databasePath, bridgeUrl, "lmm-startup-warmup", 1);
    } catch (Exception error) {
        Console.Error.WriteLine($"Search warmup skipped: {error.GetType().Name}");
    }
});
app.Lifetime.ApplicationStopping.Register(() => {
    try { SqlitePriority.TryOptimizeAndCheckpointAsync(databasePath).GetAwaiter().GetResult(); }
    catch { /* best-effort shutdown optimization */ }
});
app.MapFallback(async context => {
    if ((context.Request.Path.Value ?? "").StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { code = "API_NOT_FOUND", message = "接口不存在。" });
        return;
    }
    if (!string.IsNullOrWhiteSpace(browserWebRoot) && File.Exists(Path.Combine(browserWebRoot, "index.html"))) {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(browserWebRoot, "index.html"));
        return;
    }
    context.Response.StatusCode = StatusCodes.Status404NotFound;
});
await app.RunAsync();

static string ResolveInstallRoot(string baseDirectory)
{
    string current = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    DirectoryInfo? directory = new(current);
    if (directory.Name.Equals("bridge", StringComparison.OrdinalIgnoreCase)
        && directory.Parent?.Name.Equals("resources", StringComparison.OrdinalIgnoreCase) == true
        && directory.Parent.Parent is not null)
    {
        return directory.Parent.Parent.FullName;
    }
    if (directory.Name.Equals("resources", StringComparison.OrdinalIgnoreCase)
        && directory.Parent is not null)
    {
        return directory.Parent.FullName;
    }
    return current;
}

static Task<SqliteConnection> OpenReadOnlyAsync(string databasePath) =>
    SqlitePriority.OpenReadOnlyAsync(databasePath);

static IResult CachedImageResult(HttpContext context, ImageAssetContent content)
{
    bool diagEnabled = PerformanceDiagnosticsRuntime.Service?.Enabled == true;
    long started = diagEnabled ? Stopwatch.GetTimestamp() : 0;
    FileInfo file = new(content.Path);
    if (!file.Exists) return Results.NotFound();
    string? requestId = null;
    string? pathKey = null;
    if (diagEnabled)
    {
        requestId = PerformanceDiagnosticsRuntime.OperationId.Value ?? "unknown";
        pathKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(content.Path)))).ToLowerInvariant()[..16];
        PerformanceDiagnosticsRuntime.Service!.Record("Image", "Response", "IMAGE_FILE_OPEN", 0, "Success", null,
            new Dictionary<string, object?> { ["pathKey"] = pathKey, ["sourceBytes"] = file.Length, ["mime"] = content.ContentType, ["requestId"] = requestId, ["responsePreparation"] = "file-metadata" });
    }
    DateTime lastModifiedUtc = file.LastWriteTimeUtc.ToUniversalTime();
    string etag = $"\"lmm-{file.Length:x}-{lastModifiedUtc.Ticks:x}\"";
    // Image URLs already carry a short-lived access ticket.  Revalidating every
    // render made the NAS gateway reopen the same thumbnail on every remount,
    // even when the ticket URL and file were unchanged.  Keep the cache private
    // to the authenticated browser and bounded by the ticket lifetime.
    context.Response.Headers.CacheControl = "private, max-age=600";
    context.Response.Headers.ETag = etag;
    context.Response.Headers.LastModified = lastModifiedUtc.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    bool notModified = false;
    string ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
    if (!string.IsNullOrWhiteSpace(ifNoneMatch)) {
        foreach (string rawTag in ifNoneMatch.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            string candidate = rawTag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? rawTag[2..].Trim() : rawTag;
            if (candidate == "*" || string.Equals(candidate, etag, StringComparison.Ordinal)) {
                notModified = true;
                break;
            }
        }
    } else if (DateTimeOffset.TryParseExact(
        context.Request.Headers.IfModifiedSince.ToString(),
        "R",
        System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal,
        out DateTimeOffset ims)) {
        long fileSeconds = lastModifiedUtc.Ticks / TimeSpan.TicksPerSecond;
        long imsSeconds = ims.UtcDateTime.Ticks / TimeSpan.TicksPerSecond;
        if (fileSeconds <= imsSeconds) notModified = true;
    }
    if (notModified)
    {
        if (diagEnabled)
            PerformanceDiagnosticsRuntime.Service!.Record("Image", "Response", "IMAGE_RESPONSE_PREPARE", Stopwatch.GetElapsedTime(started).TotalMilliseconds, "NotModified", null,
                new Dictionary<string, object?> { ["requestId"] = requestId, ["statusCode"] = 304, ["responseBytes"] = 0L, ["pathKey"] = pathKey });
        return Results.StatusCode(StatusCodes.Status304NotModified);
    }
    if (diagEnabled)
        PerformanceDiagnosticsRuntime.Service!.Record("Image", "Response", "IMAGE_RESPONSE_PREPARE", Stopwatch.GetElapsedTime(started).TotalMilliseconds, "Success", null,
            new Dictionary<string, object?> { ["requestId"] = requestId, ["statusCode"] = 200, ["sourceBytes"] = file.Length, ["pathKey"] = pathKey, ["transportBoundary"] = "framework-file-result", ["responseBytesAvailable"] = false });
    return Results.File(content.Path, content.ContentType, enableRangeProcessing: true);
}

static string CleanArgumentMessage(ArgumentException error)
{
    string msg = error.Message ?? string.Empty;
    if (!string.IsNullOrEmpty(error.ParamName))
    {
        string suffix = $" (Parameter '{error.ParamName}')";
        if (msg.EndsWith(suffix, StringComparison.Ordinal))
            msg = msg[..^suffix.Length];
    }
    return msg.Trim();
}

static string ResolveDefaultDataRoot()
{
    string? explicitRoot = Environment.GetEnvironmentVariable("LMM_DATA_ROOT");
    if (!string.IsNullOrWhiteSpace(explicitRoot)) return explicitRoot.Trim();
    string? nextRoot = Environment.GetEnvironmentVariable("LMM_NEXT_DATA_ROOT");
    if (!string.IsNullOrWhiteSpace(nextRoot)) return nextRoot.Trim();
    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    if (!string.IsNullOrWhiteSpace(localAppData))
        return Path.Combine(localAppData, "local.media.manager", "数据");
    return Path.Combine(AppContext.BaseDirectory, "data-root");
}

async Task<bool> MovieHasCloudMediaFileAsync(long movieId, CancellationToken token, long? mediaFileId = null)
{
    if (!File.Exists(databasePath)) return false;
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync(token);
    await using var command = connection.CreateCommand();
    command.CommandText = mediaFileId is > 0
        ? """
          SELECT COALESCE(l.StorageType,'local')
            FROM MediaFiles f LEFT JOIN Libraries l ON l.Id=f.LibraryId
           WHERE f.Id=$file AND f.MovieId=$id
          """
        : """
          SELECT EXISTS(
              SELECT 1 FROM MediaFiles f JOIN Libraries l ON l.Id=f.LibraryId
               WHERE f.MovieId=$id AND f.MediaType='Video'
                 AND COALESCE(l.StorageType,'local') IN ('cloud_mount','remote_cloud'))
            AND NOT EXISTS(
              SELECT 1 FROM MediaFiles local JOIN Libraries ll ON ll.Id=local.LibraryId
               WHERE local.MovieId=$id AND local.MediaType='Video' AND COALESCE(ll.StorageType,'local')='local')
          """;
    command.Parameters.AddWithValueSafe("$id", movieId);
    if (mediaFileId is > 0) command.Parameters.AddWithValueSafe("$file", mediaFileId.Value);
    object? value = await command.ExecuteScalarAsync(token);
    if (mediaFileId is > 0)
        return value is string storage && storage is "cloud_mount" or "remote_cloud";
    return Convert.ToInt64(value ?? 0) != 0;
}

static string BuildStreamEndpointPath(string baseStreamPath, string? filePath)
{
    string ext = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetExtension(filePath).ToLowerInvariant();
    return ext is ".iso" or ".rmvb" or ".vob" or ".m2ts" or ".ts"
        ? $"{baseStreamPath}/video{ext}"
        : baseStreamPath;
}

static bool IsVideoFile(string path) => MediaFileExtensions.IsPlayableVideoFile(path);

static string VideoContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch {
    ".mp4" or ".m4v" => "video/mp4",
    ".webm" => "video/webm",
    ".mkv" => "video/x-matroska",
    ".mov" => "video/quicktime",
    ".ts" or ".m2ts" => "video/mp2t",
    ".avi" => "video/x-msvideo",
    ".wmv" => "video/x-ms-wmv",
    ".flv" => "video/x-flv",
    ".mpg" or ".mpeg" or ".vob" => "video/mpeg",
    ".rmvb" => "application/vnd.rn-realmedia-vbr",
    ".iso" => "application/x-iso9660-image",
    _ => "application/octet-stream",
};

public sealed record PlaybackSourceDto(string Type, string? Path = null, string? Url = null, long? MediaFileId = null, string? Extension = null, string? FnosHostPath = null);
public sealed record FolderCollectionCoverCommand(string Path, long MovieId);
public sealed record PlaybackRecordCommand(long MediaFileId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string? PlayerName = null);
public sealed record StreamTicketStateCommand(string Token, long ResourceId);
public sealed record PlaybackPositionCommand(long PositionSeconds);
public sealed record RemotePairingCreateCommand(string? DeviceName);
public sealed record RemotePairingCompleteCommand(string? DeviceCode);
public sealed record RemoteRefreshCommand(string? RefreshToken);
public sealed record ImageTicketBatchCommand(long[] Ids);
public sealed record FilenameSuffixBackfillCommand(long? LibraryId = null);
public sealed record AmaneWebSessionCommand(string? BaseUrl = null, string? ApiToken = null);
public sealed record AmaneWebSessionResult(string Mode, string TargetUrl, bool SameHost, string Message);
public sealed record ServerInfoDto(string Product, string Version, string ApiVersion, string Platform, int DatabaseSchemaVersion, IReadOnlyDictionary<string, bool> Capabilities);

internal static class AmaneWebSessionHelper
{
    public static async Task<IResult> PrepareAsync(
        AmaneWebSessionCommand? command,
        HttpContext context,
        MetadataProviderSettingsService settingsService)
    {
        AmaneSettingsDto saved = await settingsService.ReadAmaneAsync();
        string rawUrl = !string.IsNullOrWhiteSpace(command?.BaseUrl) ? command.BaseUrl!.Trim() : saved.BaseUrl.Trim();
        string rawToken = !string.IsNullOrWhiteSpace(command?.ApiToken) ? command.ApiToken!.Trim() : saved.ApiToken.Trim();
        return PrepareCore(rawUrl, rawToken, context);
    }

    internal static IResult PrepareCore(string rawUrl, string rawToken, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || rawUrl.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? target)
            || target.Scheme is not ("http" or "https")
            || string.IsNullOrWhiteSpace(target.Host)
            || !string.IsNullOrEmpty(target.UserInfo))
        {
            throw new ArgumentException("Amane 服务地址必须是没有凭据的合法 HTTP 或 HTTPS 网址。");
        }

        string cleanToken = (rawToken ?? string.Empty).Trim();
        string? requestHost = ResolveRequestHost(context);
        bool sameHost = !string.IsNullOrWhiteSpace(requestHost)
            && string.Equals(requestHost, target.Host, StringComparison.OrdinalIgnoreCase);

        if (sameHost && !string.IsNullOrEmpty(cleanToken))
        {
            context.Response.Cookies.Append("amane_token", cleanToken, new CookieOptions
            {
                Path = "/api",
                HttpOnly = true,
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                Secure = target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase),
                MaxAge = TimeSpan.FromDays(30),
            });
            return Results.Ok(new AmaneWebSessionResult(
                "cookie",
                target.AbsoluteUri,
                true,
                "已自动写入同主机登录会话，正在打开 Amane 网页。"));
        }

        if (!string.IsNullOrEmpty(cleanToken))
        {
            return Results.Ok(new AmaneWebSessionResult(
                "clipboard",
                target.AbsoluteUri,
                false,
                "Amane 与当前网页不在同一主机，已尝试复制 API Token，打开后粘贴即可登录。"));
        }

        return Results.Ok(new AmaneWebSessionResult(
            "open",
            target.AbsoluteUri,
            sameHost,
            "当前未填写 Amane API Token，已直接打开 Amane 网页。"));
    }

    internal static string? ResolveRequestHost(HttpContext context)
    {
        string? forwarded = context.Request.Headers["X-Forwarded-Host"].FirstOrDefault();
        string? raw = !string.IsNullOrWhiteSpace(forwarded)
            ? forwarded.Split(',')[0].Trim()
            : context.Request.Host.HasValue ? context.Request.Host.Host : null;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith('[') && raw.Contains(']'))
        {
            int close = raw.IndexOf(']');
            return raw[..(close + 1)];
        }
        int colon = raw.IndexOf(':');
        return colon > 0 ? raw[..colon] : raw;
    }
}

public sealed record AutoNetworkDetectCommand(
    ProviderNetworkSettingsDto? Network = null,
    bool? ForceRefresh = true,
    bool? AutoSave = true);

public sealed class BridgeProgram { }
