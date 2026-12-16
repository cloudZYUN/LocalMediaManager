using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class Dev366V3FixesTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "lmm-dev-366-v3-tests", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(root, "app.db");
    private string InstallRoot => Path.Combine(root, "install");
    private string MediaDir => Path.Combine(root, "media");
    private string StorageDir => Path.Combine(root, "storage");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(InstallRoot);
        Directory.CreateDirectory(MediaDir);
        Directory.CreateDirectory(StorageDir);
        await using var connection = new SqliteConnection($"Data Source={Database}");
        await connection.OpenAsync();
        foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)) {
            await using var command = connection.CreateCommand();
            command.CommandText = await File.ReadAllTextAsync(file);
            await command.ExecuteNonQueryAsync();
        }
        await using (var cfg = connection.CreateCommand()) {
            cfg.CommandText = """
                INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('mediaStorage.rootPath',$root,'string','2026-04-01T00:00:00Z')
                ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson;
                INSERT INTO AppSettings(Key,ValueJson,ValueType,UpdatedAt) VALUES('mediaStorage.layoutMode','"ByCode"','string','2026-04-01T00:00:00Z')
                ON CONFLICT(Key) DO UPDATE SET ValueJson=excluded.ValueJson;
                """;
            cfg.Parameters.AddWithValueSafe("$root", System.Text.Json.JsonSerializer.Serialize(StorageDir));
            await cfg.ExecuteNonQueryAsync();
        }
        string videoPath = Path.Combine(MediaDir, "ABF-340.mp4");
        await File.WriteAllBytesAsync(videoPath, [0x00, 0x00, 0x00, 0x18]);
        await using (var seed = connection.CreateCommand()) {
            seed.CommandText = """
                INSERT INTO Libraries(Id,Name,LibraryType,IsEnabled,SortOrder,CreatedAt,UpdatedAt)
                VALUES(1,'标准库','Standard',1,0,'2026-04-01T00:00:00Z','2026-04-01T00:00:00Z');
                INSERT INTO Movies(Id,Code,Title,CreatedAt,UpdatedAt)
                VALUES(1,'ABF-340','原始标题','2026-04-01T00:00:00Z','2026-04-01T00:00:00Z');
                INSERT INTO MediaFiles(Id,MovieId,LibraryId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,DurationSeconds,CreatedAt,UpdatedAt)
                VALUES(1,1,1,$path,$path,'ABF-340.mp4','.mp4',4,'Video','Local',1,'Present',3600,'2026-04-01T00:00:00Z','2026-04-01T00:00:00Z');
                """;
            seed.Parameters.AddWithValueSafe("$path", videoPath);
            await seed.ExecuteNonQueryAsync();
        }
    }

    public Task DisposeAsync()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NfoEditorDefaultSaveWritesToMediaStorageNotMovieFolder()
    {
        var resolver = new MediaStoragePathResolver(Database, InstallRoot);
        var nfo = new NfoService(Database, resolver);
        var editor = new MovieMetadataEditorService(Database, nfo, new MovieNumberExtractor(FindMovieNumberRules()));

        MovieMetadataEditorStateDto state = await editor.ReadStateAsync(1);
        Assert.NotNull(state.Nfo.TargetPath);
        Assert.StartsWith(StorageDir, state.Nfo.TargetPath!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(MediaDir, state.Nfo.TargetPath!, StringComparison.OrdinalIgnoreCase);

        MovieMetadataEditorSaveCommand cmd = new(
            "ABF-340", "修改后标题", null, "2026-03-01", 120, 8.8, null, false,
            "Prestige", "测试导演", null, null, null, [], [], [], ["Title"], true, "auto");
        MovieMetadataEditorSaveResult first = await editor.SaveAsync(1, cmd);
        Assert.True(first.NfoWritten);
        Assert.StartsWith(StorageDir, first.NfoPath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(first.NfoPath!));
        Assert.Empty(Directory.GetFiles(MediaDir, "*.nfo"));

        // Re-saving updates the same MediaStorage NFO in place without creating duplicates.
        MovieMetadataEditorSaveResult second = await editor.SaveAsync(1, cmd with { Title = "二次更新标题" });
        Assert.True(second.NfoWritten);
        Assert.Equal(first.NfoPath, second.NfoPath);
        Assert.Contains("二次更新标题", await File.ReadAllTextAsync(second.NfoPath!));
        Assert.Single(Directory.GetFiles(StorageDir, "*.nfo", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(MediaDir, "*.nfo"));
    }

    [Fact]
    public async Task IsoDiscExtractorAndLoopbackRangeServerConcatenateDvdVobsWithoutExtraction()
    {
        byte[] part1 = Enumerable.Range(0, 3500).Select(i => (byte)(i % 251)).ToArray();
        byte[] part2 = Enumerable.Range(0, 3000).Select(i => (byte)((i * 7 + 13) % 251)).ToArray();
        string isoPath = Path.Combine(root, "sample-dvd.iso");
        BuildSyntheticDvdIso9660(isoPath, ("VTS_01_1.VOB", part1), ("VTS_01_2.VOB", part2));

        IsoFeatureDescriptor? plan = IsoDiscStreamExtractor.TryExtractMainFeature(isoPath);
        Assert.NotNull(plan);
        Assert.Equal("dvd", plan!.Kind);
        Assert.Equal(2, plan.Extents.Count);
        Assert.Equal(part1.Length + part2.Length, plan.TotalLength);

        string url = IsoLoopbackRangeServer.Shared.Register(isoPath, plan);
        using var http = new HttpClient();
        byte[] full = await http.GetByteArrayAsync(url);
        Assert.Equal(part1.Concat(part2).ToArray(), full);

        // Range spanning across non-contiguous VTS_01_1.VOB -> VTS_01_2.VOB boundary
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(3400, 3699);
        using HttpResponseMessage resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        byte[] slice = await resp.Content.ReadAsByteArrayAsync();
        Assert.Equal(300, slice.Length);
        Assert.Equal(part1.Concat(part2).Skip(3400).Take(300).ToArray(), slice);
    }

    [Fact]
    public void ResourceAccessTicketAcceptsStreamFileNameSuffixAndRejectsHlsMismatch()
    {
        var tickets = new ResourceAccessTicketService();
        string token = tickets.Issue(42, "stream", TimeSpan.FromMinutes(10), "video").Token;

        Assert.True(tickets.ValidateForRequestPath(token, "/api/videos/42/stream"));
        Assert.True(tickets.ValidateForRequestPath(token, "/api/videos/42/stream/video.iso"));
        Assert.False(tickets.ValidateForRequestPath(token, "/api/videos/42/stream/hls"));
        Assert.False(tickets.ValidateForRequestPath(token, "/api/videos/43/stream/video.iso"));

        string mfToken = tickets.Issue(9, "stream", TimeSpan.FromMinutes(10), "video").Token;
        Assert.True(tickets.ValidateForRequestPath(mfToken, "/api/videos/42/media-files/9/stream/video.rmvb"));
        Assert.False(tickets.ValidateForRequestPath(mfToken, "/api/videos/42/media-files/9/stream/hls"));
        Assert.False(tickets.ValidateForRequestPath(mfToken, "/api/videos/42/media-files/10/stream/video.rmvb"));
    }

    [Fact]
    public async Task ActorHealthAuditPlanIsDefaultEnabledAt0132AndRecordsTasksAndSnapshot()
    {
        AutomationPlanDefinition? plan = AutomationSchedulerCore.FindBuiltIn(AutomationSchedulerCore.ActorHealthAuditPlanKey);
        Assert.NotNull(plan);
        Assert.True(plan!.DefaultEnabled);
        Assert.Equal("ActorHealthAudit", plan.TaskType);

        AutomationScheduleDefinition? schedule = AutomationSchedulerCore.FindBuiltInSchedule(AutomationSchedulerCore.ActorHealthAuditPlanKey, "default");
        Assert.NotNull(schedule);
        Assert.Equal(AutomationScheduleKind.DailyLocalTime, schedule!.ScheduleKind);
        Assert.Equal(new TimeOnly(1, 32), schedule.RunAt);
        Assert.Equal(127, schedule.DaysOfWeekMask);

        var catalog = new ActorCatalogService(Database);
        var logs = new TaskLogService(Database);
        var auditService = new ActorHealthAuditTaskService(Database, catalog, logs, "http://127.0.0.1:47831");

        ActorHealthAuditSummaryDto result = await auditService.RunAuditAsync("Manual");
        Assert.True(result.TaskId > 0);
        Assert.Equal(0, result.TotalActionableCount);

        ActorHealthAuditSummaryDto? latest = await auditService.ReadLatestAsync();
        Assert.NotNull(latest);
        Assert.Equal(result.TaskId, latest!.TaskId);

        long manualFixTaskId = await auditService.RecordManualFixAsync(new ActorMaintenanceTaskRecordCommand(
            "一键安全修复完成：合并 2 组高置信重复。", 2, 0, 0, 0, 0, 0));
        Assert.True(manualFixTaskId > result.TaskId);

        await using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Tasks WHERE TaskType IN ('ActorHealthAudit','ActorMaintenanceFix') AND Status='Completed'";
        Assert.Equal(2L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public void FailureClassificationDistinguishesSourceNoDataFromServiceError()
    {
        SyncFailureSummary previewMissing = MetadataSyncFailureCatalog.Classify(
            "CompletedWithWarnings",
            "仍缺少 预览图。来源 FANZA 未提供 Preview 图片地址。 Preview 1 项 (FANZA/未提供地址)");
        Assert.Equal("SourceNoData", previewMissing.Category);
        Assert.Equal("来源暂无该项资料", previewMissing.Label);

        SyncFailureSummary healthSkipped = MetadataSyncFailureCatalog.Classify(
            "CompletedWithWarnings",
            "来源 JavBus 健康检查未通过，已跳过。");
        Assert.Equal("HealthSkipped", healthSkipped.Category);

        SyncFailureSummary realNetwork = MetadataSyncFailureCatalog.Classify(
            "Failed",
            "Connection refused (192.0.2.10:8080)");
        Assert.Equal("ConnectionRefused", realNetwork.Category);
    }

    [Fact]
    public async Task TaskListReadClassifiesCompletedWithWarningsPreviewSourceNoData()
    {
        await using (var conn = new SqliteConnection($"Data Source={Database}")) {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,CurrentMovieId,Provider,ErrorMessage,ResultSummary,CreatedAt,CompletedAt,UpdatedAt)
                VALUES('Preview','CompletedWithWarnings','CompletedWithWarnings',100,1,1,1,'FANZA','仍缺少 预览图。来源 FANZA 未提供 Preview 图片地址。 Preview 1 项 (FANZA/未提供地址)','仍缺少 预览图。','2026-04-01T00:00:00Z','2026-04-01T00:00:00Z','2026-04-01T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        var tasks = await ProductReader.ReadTasksAsync(Database, 20);
        var previewTask = Assert.Single(tasks, t => t.Type == "Preview");
        Assert.Equal("SourceNoData", previewTask.FailureCategory);
        Assert.Equal("来源暂无该项资料", previewTask.FailureLabel);
    }

    [Fact]
    public void IsoDiscExtractorParsesJolietSvdMixedCaseVideoFile()
    {
        byte[] payload = Enumerable.Range(0, 4096).Select(i => (byte)(i % 239)).ToArray();
        string isoPath = Path.Combine(root, "joliet-test-5s.iso");
        const int sector = 2048;
        int totalSectors = 22;
        byte[] image = new byte[totalSectors * sector];
        // PVD at LBA 16 (empty root)
        int pvd = 16 * sector;
        image[pvd] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, pvd + 1);
        image[pvd + 6] = 1;
        WriteBothEndian32(image, pvd + 80, (uint)totalSectors);
        WriteBothEndian16(image, pvd + 128, (ushort)sector);
        WriteDirRecord(image, pvd + 156, 18, (uint)sector, 0x02, [0x00]);
        // Joliet SVD at LBA 17
        int svd = 17 * sector;
        image[svd] = 2;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, svd + 1);
        image[svd + 6] = 1;
        Encoding.ASCII.GetBytes("%/E").CopyTo(image, svd + 88);
        WriteBothEndian32(image, svd + 80, (uint)totalSectors);
        WriteBothEndian16(image, svd + 128, (ushort)sector);
        WriteDirRecord(image, svd + 156, 19, (uint)sector, 0x02, [0x00]);
        // Terminator at LBA 18? Put empty PVD root at 18 and Joliet root at 19, file at 20..21
        int pvdRoot = 18 * sector;
        pvdRoot += WriteDirRecord(image, pvdRoot, 18, (uint)sector, 0x02, [0x00]);
        WriteDirRecord(image, pvdRoot, 18, (uint)sector, 0x02, [0x01]);
        int jolietRoot = 19 * sector;
        jolietRoot += WriteDirRecord(image, jolietRoot, 19, (uint)sector, 0x02, [0x00]);
        jolietRoot += WriteDirRecord(image, jolietRoot, 19, (uint)sector, 0x02, [0x01]);
        byte[] utf16Name = Encoding.BigEndianUnicode.GetBytes("test-5s.mp4;1");
        WriteDirRecord(image, jolietRoot, 20, (uint)payload.Length, 0x00, utf16Name);
        Buffer.BlockCopy(payload, 0, image, 20 * sector, payload.Length);
        File.WriteAllBytes(isoPath, image);

        IsoFeatureDescriptor? plan = IsoDiscStreamExtractor.TryExtractMainFeature(isoPath);
        Assert.NotNull(plan);
        Assert.Equal("data-video", plan!.Kind);
        Assert.Equal(".mp4", plan.VirtualExtension);
        Assert.Equal(payload.Length, plan.TotalLength);
    }

    private static string FindMovieNumberRules()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(dir)) {
            string candidate = Path.Combine(dir, "docs", "metadata", "movie-number-rules.json");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.Combine(AppContext.BaseDirectory, "movie-number-rules.json");
    }

    private static void BuildSyntheticDvdIso9660(string path, params (string Name, byte[] Data)[] vobs)
    {
        const int sector = 2048;
        // Layout:
        // LBA 16: Primary Volume Descriptor
        // LBA 17: Volume Descriptor Set Terminator
        // LBA 18: Root Directory (contains VIDEO_TS directory at LBA 19)
        // LBA 19: VIDEO_TS Directory (contains each VOB file starting at LBA 20+)
        int nextLba = 20;
        var entries = new List<(string Name, int Lba, byte[] Data)>();
        foreach (var (name, data) in vobs) {
            entries.Add((name, nextLba, data));
            nextLba += (data.Length + sector - 1) / sector;
        }

        byte[] image = new byte[nextLba * sector];

        // Primary Volume Descriptor (LBA 16)
        int pvd = 16 * sector;
        image[pvd + 0] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, pvd + 1);
        image[pvd + 6] = 1;
        WriteBothEndian32(image, pvd + 80, (uint)nextLba);
        WriteBothEndian16(image, pvd + 128, (ushort)sector);
        // Root directory record at PVD + 156 (34 bytes)
        WriteDirRecord(image, pvd + 156, 18, (uint)sector, 0x02, [0x00]);

        // Terminator (LBA 17)
        int term = 17 * sector;
        image[term + 0] = 255;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, term + 1);
        image[term + 6] = 1;

        // Root directory (LBA 18)
        int rootOff = 18 * sector;
        rootOff += WriteDirRecord(image, rootOff, 18, (uint)sector, 0x02, [0x00]);
        rootOff += WriteDirRecord(image, rootOff, 18, (uint)sector, 0x02, [0x01]);
        WriteDirRecord(image, rootOff, 19, (uint)sector, 0x02, Encoding.ASCII.GetBytes("VIDEO_TS"));

        // VIDEO_TS directory (LBA 19)
        int vtsOff = 19 * sector;
        vtsOff += WriteDirRecord(image, vtsOff, 19, (uint)sector, 0x02, [0x00]);
        vtsOff += WriteDirRecord(image, vtsOff, 18, (uint)sector, 0x02, [0x01]);
        foreach (var (name, lba, data) in entries) {
            vtsOff += WriteDirRecord(image, vtsOff, (uint)lba, (uint)data.Length, 0x00, Encoding.ASCII.GetBytes(name + ";1"));
            Buffer.BlockCopy(data, 0, image, lba * sector, data.Length);
        }

        File.WriteAllBytes(path, image);
    }

    private static int WriteDirRecord(byte[] buf, int offset, uint lba, uint length, byte flags, byte[] nameBytes)
    {
        int recLen = 33 + nameBytes.Length;
        if ((recLen & 1) == 1) recLen++;
        buf[offset + 0] = (byte)recLen;
        WriteBothEndian32(buf, offset + 2, lba);
        WriteBothEndian32(buf, offset + 10, length);
        buf[offset + 25] = flags;
        buf[offset + 32] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, buf, offset + 33, nameBytes.Length);
        return recLen;
    }

    private static void WriteBothEndian32(byte[] buf, int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), value);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), value);
    }

    private static void WriteBothEndian16(byte[] buf, int offset, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(offset, 2), value);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset + 2, 2), value);
    }
}
