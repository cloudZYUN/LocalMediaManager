using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record OrphanCleanupItem(long ResourceId,string Status,string Message);
public sealed record OrphanCleanupResult(int Total,int Success,int Failed,IReadOnlyList<OrphanCleanupItem> Items);

public sealed partial class SafeDeleteWorkflowService
{
    private static async Task<bool> HasResourceReferenceAsync(SqliteConnection db,SqliteTransaction? tx,string path,CancellationToken token)
    {
        var referenced = await FindReferencedPathsAsync(db, tx, [path], token);
        return referenced.Count > 0;
    }

    private static async Task<HashSet<string>> FindReferencedPathsAsync(
        SqliteConnection db, SqliteTransaction? tx, IEnumerable<string?> paths, CancellationToken token)
    {
        var aliasToKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string? path in paths) {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string key = ReferenceKey(path);
            foreach (string alias in MediaMutationGuard.Aliases(path))
                aliasToKey.TryAdd(alias, key);
        }
        var hitKeys = new HashSet<string>(StringComparer.Ordinal);
        if (aliasToKey.Count == 0) return hitKeys;

        bool hasActors = await HasTableAsync(db, "Actors", token, tx);
        var clauses = new List<string>(6);
        foreach (var (table, column, owner) in new[] {
            ("Movies", "NfoPath", "Id"),
            ("MediaFiles", "FilePath", "MovieId"),
            ("Images", "FilePath", "MovieId"),
            ("NfoDocuments", "FilePath", "MovieId"),
            ("ImageCacheEntries", "CachePath", "MovieId"),
            ("ImageCacheEntries", "SourceImagePath", "MovieId"),
        }) {
            if (!await HasTableAsync(db, table, token, tx)) continue;
            string liveOwnerFilter = table switch {
                "Movies" => string.Empty,
                "Images" or "ImageCacheEntries" => hasActors
                    ? $" AND (({table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner})) OR ({table}.{owner} IS NULL AND {table}.ActorId IS NOT NULL AND EXISTS(SELECT 1 FROM Actors a WHERE a.Id={table}.ActorId)))"
                    : $" AND ({table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner}))",
                _ => $" AND {table}.{owner} IS NOT NULL AND EXISTS(SELECT 1 FROM Movies m WHERE m.Id={table}.{owner})",
            };
            clauses.Add($"SELECT {column} FROM {table} WHERE {column} IN (SELECT value FROM json_each($paths)){liveOwnerFilter}");
        }
        if (clauses.Count == 0) return hitKeys;

        await using var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = string.Join(" UNION ALL ", clauses);
        q.Parameters.AddWithValueSafe("$paths", JsonSerializer.Serialize(aliasToKey.Keys.ToArray()));
        await using var rows = await q.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token)) {
            if (!rows.IsDBNull(0) && aliasToKey.TryGetValue(rows.GetString(0), out string? hit))
                hitKeys.Add(hit);
        }
        return hitKeys;
    }

    private async Task RunOrphanCleanupAsync(long taskId,OrphanTaskPayload payload,CancellationToken token)
    {
        using var taskDiagnostic = new DeleteDiagnosticStage("ORPHAN_CLEANUP_EXECUTION", taskId, count: payload.Items.Count);
        if(permanentFiles is null) throw new PlatformNotSupportedException("受控文件能力未配置。");
        var results=new List<OrphanCleanupItem>();
        await using(var db=await OpenAsync(SqliteOpenMode.ReadOnly,token)) {
            string? json=await ScalarTextAsync(db,"SELECT ResultJson FROM Tasks WHERE Id=$id",token,("$id",taskId));
            if(!string.IsNullOrWhiteSpace(json)) results.AddRange(JsonSerializer.Deserialize<OrphanCleanupResult>(json)!.Items.Where(i=>i.Status is "Success" or "Superseded"));
        }
        var doneSet = results.Select(r => r.ResourceId).ToHashSet();
        OrphanResourceItem[] pendingItems = payload.Items.Where(i => !doneSet.Contains(i.Id)).ToArray();

        const int ChunkSize = 48;
        foreach (OrphanResourceItem[] chunk in pendingItems.Chunk(ChunkSize)) {
            await EnsureRunnableAsync(taskId, token);
            var outcomeMap = new Dictionary<long, OrphanCleanupItem>(chunk.Length);
            var readyForDelete = new List<(OrphanResourceItem Item, string Plan, bool IsResume)>(chunk.Length);

            // Phase 1: Batch prepare transaction — check current rows, active fences, references & insert protections once.
            string[] chunkKeys = chunk.Select(i => "resource:" + i.Id).ToArray();
            long[] chunkIds = chunk.Select(i => i.Id).ToArray();
            long[] chunkMovieIds = chunk.Where(i => i.OriginalMovieId is > 0).Select(i => i.OriginalMovieId!.Value).Distinct().ToArray();
            string[] chunkPaths = chunk.Where(i => i.Path is not null).Select(i => i.Path!).Distinct(StringComparer.Ordinal).ToArray();

            IDisposable? chunkAdmission = chunkPaths.Length > 0
                ? await MediaMutationGuard.DeletionAdmissionAsync(databasePath, 0, chunkPaths, token)
                : null;
            try {
                await using var db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
                var existingRows = new Dictionary<long, (string? Path, string? MetadataJson, string Classification, long? OriginalMovieId)>(chunk.Length);
                await using (var rq = db.CreateCommand()) {
                    rq.CommandText = "SELECT Id,Path,MetadataJson,Classification,OriginalMovieId FROM RetainedResources WHERE Id IN (SELECT value FROM json_each($ids))";
                    rq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(chunkIds));
                    await using var rows = await rq.ExecuteReaderAsync(token);
                    while (await rows.ReadAsync(token)) {
                        existingRows[rows.GetInt64(0)] = (
                            rows.IsDBNull(1) ? null : rows.GetString(1),
                            rows.IsDBNull(2) ? null : rows.GetString(2),
                            rows.GetString(3),
                            rows.IsDBNull(4) ? null : rows.GetInt64(4));
                    }
                }

                var existingProtections = new Dictionary<string, (long TaskId, string PlanJson)>(chunk.Length, StringComparer.Ordinal);
                await using (var pq = db.CreateCommand()) {
                    pq.CommandText = "SELECT ProtectionKey,TaskId,PlanJson FROM DeleteProtections WHERE ProtectionKey IN (SELECT value FROM json_each($keys))";
                    pq.Parameters.AddWithValueSafe("$keys", JsonSerializer.Serialize(chunkKeys));
                    await using var rows = await pq.ExecuteReaderAsync(token);
                    while (await rows.ReadAsync(token))
                        existingProtections[rows.GetString(0)] = (rows.GetInt64(1), rows.GetString(2));
                }

                HashSet<long> pendingMovies = await PendingResourceMoviesAsync(db, taskId, token);
                var existingMovies = new HashSet<long>();
                if (chunkMovieIds.Length > 0) {
                    await using var mq = db.CreateCommand();
                    mq.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($mids))";
                    mq.Parameters.AddWithValueSafe("$mids", JsonSerializer.Serialize(chunkMovieIds));
                    await using var rows = await mq.ExecuteReaderAsync(token);
                    while (await rows.ReadAsync(token)) existingMovies.Add(rows.GetInt64(0));
                }
                HashSet<string> referencedPaths = await FindReferencedPathsAsync(db, null, chunkPaths, token);

                var newFences = new List<(OrphanResourceItem Item, string Key, string Plan)>(chunk.Length);
                foreach (OrphanResourceItem item in chunk) {
                    string key = "resource:" + item.Id;
                    if (!existingRows.TryGetValue(item.Id, out var row)) {
                        outcomeMap[item.Id] = new(item.Id, "Failed", "资源已被其他任务处理，请刷新资源结果。 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                        continue;
                    }
                    if (row.Classification == "Deleted") {
                        outcomeMap[item.Id] = new(item.Id, "Success", "资源已完成清理，跳过重复处理。");
                        continue;
                    }
                    string plan = JsonSerializer.Serialize(item);
                    if (existingProtections.TryGetValue(key, out var fence)) {
                        if (fence.TaskId != taskId || !string.Equals(fence.PlanJson, plan, StringComparison.Ordinal)) {
                            outcomeMap[item.Id] = new(item.Id, "Failed", $"资源由任务 #{fence.TaskId} 保护，禁止替换原清理计划，请继续原任务。 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                            continue;
                        }
                        readyForDelete.Add((item, plan, true));
                        continue;
                    }
                    try {
                        if (row.Path != item.Path || row.OriginalMovieId != item.OriginalMovieId)
                            throw new IOException("资源归属或路径已改变，禁止清理。");
                        if (item.Kind == "Metadata" && (row.MetadataJson is null || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.MetadataJson))) != item.IdentityTicket))
                            throw new IOException("元数据存档身份已改变，禁止清理。");
                        if (item.OriginalMovieId.HasValue && existingMovies.Contains(item.OriginalMovieId.Value))
                            throw new IOException("影片仍然有效，禁止清理关联资源。");
                        if (item.OriginalMovieId.HasValue && pendingMovies.Contains(item.OriginalMovieId.Value))
                            throw new IOException("未完成任务仍可能使用资源，未执行清理。");
                        if (item.Path is not null && referencedPaths.Contains(ReferenceKey(item.Path)))
                            throw new IOException("资源出现新的共享引用，禁止清理。");
                        newFences.Add((item, key, plan));
                        readyForDelete.Add((item, plan, false));
                    }
                    catch (Exception ex) {
                        outcomeMap[item.Id] = new(item.Id, "Failed", ex.Message + " 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                    }
                }

                if (newFences.Count > 0) {
                    using var prepareDiagnostic = new DeleteDiagnosticStage("ORPHAN_PREPARE_TRANSACTION", taskId, count: newFences.Count);
                    await using var tx = db.BeginTransaction(deferred: false);
                    prepareDiagnostic.Acquired();
                    string at = Now();
                    await using var protect = db.CreateCommand();
                    protect.Transaction = tx;
                    protect.CommandText = "INSERT INTO DeleteProtections(ProtectionKey,ResourceId,TaskId,PlanJson,BackupPath,CreatedAt) VALUES($key,$resource,$task,$plan,'',$at)";
                    var pKey = protect.Parameters.Add("$key", SqliteType.Text);
                    var pRes = protect.Parameters.Add("$resource", SqliteType.Integer);
                    protect.Parameters.AddWithValueSafe("$task", taskId);
                    var pPlan = protect.Parameters.Add("$plan", SqliteType.Text);
                    protect.Parameters.AddWithValueSafe("$at", at);

                    await using var pathCmd = db.CreateCommand();
                    pathCmd.Transaction = tx;
                    pathCmd.CommandText = "INSERT INTO DeleteProtectedPaths(Path,ProtectionKey) VALUES($path,$key)";
                    var ppPath = pathCmd.Parameters.Add("$path", SqliteType.Text);
                    var ppKey = pathCmd.Parameters.Add("$key", SqliteType.Text);

                    foreach (var entry in newFences) {
                        pKey.Value = entry.Key;
                        pRes.Value = entry.Item.Id;
                        pPlan.Value = entry.Plan;
                        await protect.ExecuteNonQueryAsync(token);
                        if (entry.Item.Path is not null) {
                            foreach (string alias in MediaMutationGuard.Aliases(entry.Item.Path).Distinct(StringComparer.Ordinal)) {
                                ppPath.Value = alias;
                                ppKey.Value = entry.Key;
                                await pathCmd.ExecuteNonQueryAsync(token);
                            }
                        }
                    }
                    await tx.CommitAsync(token);
                    prepareDiagnostic.Complete();
                }
            }
            finally { chunkAdmission?.Dispose(); }

            // Phase 2: Parallel file deletion outside SQLite transactions and locks.
            await EnsureRunnableAsync(taskId, token);
            var fileTargets = new List<(OrphanResourceItem Item, string Plan)>();
            var readyNonFile = new List<(OrphanResourceItem Item, string Plan)>();
            foreach (var entry in readyForDelete) {
                if (entry.Item.Path is null) { readyNonFile.Add((entry.Item, entry.Plan)); continue; }
                if (string.IsNullOrWhiteSpace(entry.Item.IdentityTicket)) {
                    if (entry.Item.Classification == "Unknown" && !SafeFileExists(entry.Item.Path)) {
                        readyNonFile.Add((entry.Item, entry.Plan));
                        continue;
                    }
                    outcomeMap[entry.Item.Id] = new(entry.Item.Id, "Failed", "资源缺少扫描身份。 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                    continue;
                }
                fileTargets.Add((entry.Item, entry.Plan));
            }

            IReadOnlyDictionary<string, Exception?> deleteErrors = new Dictionary<string, Exception?>(StringComparer.Ordinal);
            if (fileTargets.Count > 0) {
                using var fileDiagnostic = new DeleteDiagnosticStage("ORPHAN_DELETE_FILE", taskId, count: fileTargets.Count);
                deleteErrors = await permanentFiles.DeleteBatchAsync(
                    fileTargets.Select(t => (t.Item.Path!, t.Item.IdentityTicket!, taskId, Math.Max(1L, t.Item.OriginalMovieId ?? t.Item.Id))).ToArray(),
                    token);
                if (deleteErrors.Values.All(e => e is null)) fileDiagnostic.Complete();
                else fileDiagnostic.Failed(deleteErrors.Values.First(e => e is not null)!);
            }

            var deletedOk = new List<(OrphanResourceItem Item, string Plan)>(readyNonFile);
            foreach (var entry in fileTargets) {
                if (!deleteErrors.TryGetValue(entry.Item.Path!, out Exception? err) || err is null) {
                    deletedOk.Add(entry);
                    continue;
                }
                bool released = err is IOException && err.Message.StartsWith("文件身份已改变或未经本任务删除", StringComparison.Ordinal)
                    && await TryReleaseStaleIdentityProtectionAsync(taskId, entry.Item, token);
                string recovery = released
                    ? "已确认原任务没有隔离中的文件，旧身份计划已安全终止并解除保护；请重新扫描后再清理当前文件。"
                    : "未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。";
                outcomeMap[entry.Item.Id] = new(entry.Item.Id, released ? "Superseded" : "Failed", err.Message + " " + recovery);
            }

            // Phase 3: Batch final transaction — finalize all deleted items & persist chunk receipt once.
            await using (var db = await OpenAsync(SqliteOpenMode.ReadWrite, token)) {
                using var finalDiagnostic = new DeleteDiagnosticStage("ORPHAN_FINAL_TRANSACTION", taskId, count: chunk.Length);
                await using var tx = db.BeginTransaction(deferred: false);
                finalDiagnostic.Acquired();

                var verifiedOk = new List<OrphanResourceItem>(deletedOk.Count);
                if (deletedOk.Count > 0) {
                    long[] okIds = deletedOk.Select(x => x.Item.Id).ToArray();
                    string[] okKeys = deletedOk.Select(x => "resource:" + x.Item.Id).ToArray();
                    string[] okPaths = deletedOk.Where(x => x.Item.Path is not null).Select(x => x.Item.Path!).Distinct(StringComparer.Ordinal).ToArray();
                    HashSet<string> lateRefs = okPaths.Length > 0 ? await FindReferencedPathsAsync(db, tx, okPaths, token) : [];
                    var ownedProtections = new Dictionary<string, (long TaskId, string PlanJson)>(okKeys.Length, StringComparer.Ordinal);
                    await using (var pq = db.CreateCommand()) {
                        pq.Transaction = tx;
                        pq.CommandText = "SELECT ProtectionKey,TaskId,PlanJson FROM DeleteProtections WHERE ProtectionKey IN (SELECT value FROM json_each($keys))";
                        pq.Parameters.AddWithValueSafe("$keys", JsonSerializer.Serialize(okKeys));
                        await using var rows = await pq.ExecuteReaderAsync(token);
                        while (await rows.ReadAsync(token)) ownedProtections[rows.GetString(0)] = (rows.GetInt64(1), rows.GetString(2));
                    }

                    foreach (var entry in deletedOk) {
                        string key = "resource:" + entry.Item.Id;
                        if (entry.Item.Path is not null && lateRefs.Contains(ReferenceKey(entry.Item.Path))) {
                            outcomeMap[entry.Item.Id] = new(entry.Item.Id, "Failed", "资源出现新的共享引用，禁止清理。 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                            continue;
                        }
                        if (!ownedProtections.TryGetValue(key, out var p) || p.TaskId != taskId || !string.Equals(p.PlanJson, entry.Plan, StringComparison.Ordinal)) {
                            outcomeMap[entry.Item.Id] = new(entry.Item.Id, "Failed", "资源保护归属已改变，保留恢复依据。 未完成资源及保护状态保留；请查看保护任务及文件收据后重试原任务。");
                            continue;
                        }
                        verifiedOk.Add(entry.Item);
                        outcomeMap[entry.Item.Id] = new(entry.Item.Id, "Success", entry.Item.Kind == "Metadata" ? "孤立元数据存档已清理。" : "孤立文件已安全删除。");
                    }

                    if (verifiedOk.Count > 0) {
                        string verifiedKeysJson = JsonSerializer.Serialize(verifiedOk.Select(x => "resource:" + x.Id).ToArray());
                        string verifiedIdsJson = JsonSerializer.Serialize(verifiedOk.Select(x => x.Id).ToArray());
                        long cConfirmed = verifiedOk.Count(x => x.Classification == "Confirmed");
                        long cPossible = verifiedOk.Count(x => x.Classification == "Possible");
                        long cUnknown = verifiedOk.Count(x => x.Classification == "Unknown");
                        long cBytes = verifiedOk.Where(x => x.Classification == "Confirmed").Sum(x => x.Size);

                        await using var finish = db.CreateCommand();
                        finish.Transaction = tx;
                        finish.CommandText = """
                            DELETE FROM DeleteProtectedPaths WHERE ProtectionKey IN (SELECT value FROM json_each($keys));
                            DELETE FROM DeleteProtections WHERE TaskId=$task AND ProtectionKey IN (SELECT value FROM json_each($keys));
                            UPDATE RetainedResources SET Classification='Deleted',MetadataJson=NULL,UpdatedAt=$at WHERE Id IN (SELECT value FROM json_each($ids));
                            UPDATE OrphanResourceScan SET IsStale=1,
                                Total=MAX(0, Total - $cTotal),
                                Confirmed=MAX(0, Confirmed - $cConfirmed),
                                Possible=MAX(0, Possible - $cPossible),
                                Unknown=MAX(0, Unknown - $cUnknown),
                                EstimatedBytes=MAX(0, EstimatedBytes - $cBytes)
                            WHERE Id=1
                            """;
                        finish.Parameters.AddWithValueSafe("$keys", verifiedKeysJson);
                        finish.Parameters.AddWithValueSafe("$task", taskId);
                        finish.Parameters.AddWithValueSafe("$at", Now());
                        finish.Parameters.AddWithValueSafe("$ids", verifiedIdsJson);
                        finish.Parameters.AddWithValueSafe("$cTotal", verifiedOk.Count);
                        finish.Parameters.AddWithValueSafe("$cConfirmed", cConfirmed);
                        finish.Parameters.AddWithValueSafe("$cPossible", cPossible);
                        finish.Parameters.AddWithValueSafe("$cUnknown", cUnknown);
                        finish.Parameters.AddWithValueSafe("$cBytes", cBytes);
                        await finish.ExecuteNonQueryAsync(token);
                    }
                }

                foreach (OrphanResourceItem item in chunk) {
                    if (outcomeMap.TryGetValue(item.Id, out OrphanCleanupItem? outcome))
                        results.Add(outcome);
                }
                await SaveOrphanReceiptAsync(db, tx, taskId, payload.Items.Count, results, token);
                await tx.CommitAsync(token);
                finalDiagnostic.Complete();
            }

            foreach (OrphanResourceItem item in chunk) {
                if (!outcomeMap.TryGetValue(item.Id, out OrphanCleanupItem? outcome)) continue;
                if (outcome.Status == "Success")
                    await logs.EnqueueDetachedAsync(taskId, "Info", $"资源 #{item.Id}：{outcome.Message}", token);
                else
                    await logs.WriteAsync(taskId, "Error", $"资源 #{item.Id}：{outcome.Message}", token);
            }
        }
        int failed=results.Count(r=>r.Status!="Success");
        string status=failed==0?"Completed":results.Any(r=>r.Status=="Success")?"CompletedWithErrors":"Failed";
        await using var last=await OpenAsync(SqliteOpenMode.ReadWrite,token);
        await using (var finalTx=last.BeginTransaction(deferred:false)) {
            await using var reconcile=last.CreateCommand(); reconcile.Transaction=finalTx;
            reconcile.CommandText="""
                UPDATE OrphanResourceScan SET
                    Total=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted'),
                    Confirmed=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Confirmed'),
                    Possible=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Possible'),
                    Unknown=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Unknown'),
                    EstimatedBytes=(SELECT COALESCE(SUM(s.Size),0) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Confirmed')
                WHERE Id=1;
                UPDATE Tasks SET Status=$status,Stage=$status,Progress=100,CompletedAt=$at,UpdatedAt=$at,ErrorMessage=$error WHERE Id=$id;
                """;
            reconcile.Parameters.AddWithValueSafe("$status",status);
            reconcile.Parameters.AddWithValueSafe("$at",Now());
            reconcile.Parameters.AddWithValueSafe("$error",(object?)(failed==0?null:$"{failed} 项资源清理未完成，请查看逐项结果并重试。")??DBNull.Value);
            reconcile.Parameters.AddWithValueSafe("$id",taskId);
            await reconcile.ExecuteNonQueryAsync(token);
            await finalTx.CommitAsync(token);
        }
        taskDiagnostic.Complete(failed == 0 ? "Success" : "Failed");
    }

    private async Task<bool> TryReleaseStaleIdentityProtectionAsync(long taskId, OrphanResourceItem item, CancellationToken token)
    {
        if (item.Path is null || string.IsNullOrWhiteSpace(item.IdentityTicket) || permanentFiles is null) return false;
        try {
            // File identity and task receipt checks happen without a SQLite write lock.
            var current = await permanentFiles.InspectAsync(item.Path, Math.Max(1, item.OriginalMovieId ?? item.Id), token);
            if (string.Equals(current.Ticket, item.IdentityTicket, StringComparison.Ordinal)) return false;
            var receipt = await permanentFiles.InspectDeleteStateAsync(item.Path, item.IdentityTicket, taskId, token);
            if (!receipt.IsConclusive || receipt.HasStagedFile) return false;

            using var admission = await MediaMutationGuard.DeletionAdmissionAsync(databasePath, item.OriginalMovieId ?? 0, [item.Path], token);
            await using var db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
            await using var tx = db.BeginTransaction(deferred: false);
            string plan = JsonSerializer.Serialize(item);
            await using (var owner = db.CreateCommand()) {
                owner.Transaction = tx;
                owner.CommandText = "SELECT COUNT(*) FROM DeleteProtections WHERE ProtectionKey=$key AND ResourceId=$resource AND TaskId=$task AND PlanJson=$plan";
                owner.Parameters.AddWithValueSafe("$key", "resource:" + item.Id); owner.Parameters.AddWithValueSafe("$resource", item.Id);
                owner.Parameters.AddWithValueSafe("$task", taskId); owner.Parameters.AddWithValueSafe("$plan", plan);
                if (Convert.ToInt64(await owner.ExecuteScalarAsync(token)) != 1) return false;
            }
            // Recheck resource ownership and every live DB reference before releasing its fence.
            await ValidateOrphanAsync(db, tx, item, token);
            await using (var release = db.CreateCommand()) {
                release.Transaction = tx;
                release.CommandText = "DELETE FROM DeleteProtectedPaths WHERE ProtectionKey=$key; DELETE FROM DeleteProtections WHERE ProtectionKey=$key AND ResourceId=$resource AND TaskId=$task AND PlanJson=$plan; UPDATE RetainedResources SET Classification='PendingScan',IdentityTicket=NULL,ScanTaskId=NULL,Reason=$reason,UpdatedAt=$at WHERE Id=$resource AND Classification<>'Deleted'; UPDATE OrphanResourceScan SET IsStale=1,Revision=Revision+1 WHERE Id=1";
                release.Parameters.AddWithValueSafe("$key", "resource:" + item.Id); release.Parameters.AddWithValueSafe("$resource", item.Id);
                release.Parameters.AddWithValueSafe("$task", taskId); release.Parameters.AddWithValueSafe("$plan", plan);
                release.Parameters.AddWithValueSafe("$reason", "文件身份与已确认计划不同；旧计划已在无隔离文件且无共享引用后终止，需重新扫描。");
                release.Parameters.AddWithValueSafe("$at", Now());
                await release.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
            return true;
        } catch (OperationCanceledException) { throw; }
        catch (Exception error) {
            await logs.WriteAsync(taskId, "Warning", $"资源 #{item.Id} 的旧身份保护未解除：{error.Message}", CancellationToken.None);
            return false;
        }
    }

    private static async Task ValidateOrphanAsync(SqliteConnection db,SqliteTransaction? tx,OrphanResourceItem item,CancellationToken token)
    {
        await using var q=db.CreateCommand();q.Transaction=tx;
        q.CommandText="SELECT Path,MetadataJson,Classification,OriginalMovieId FROM RetainedResources WHERE Id=$id";q.Parameters.AddWithValueSafe("$id",item.Id);
        await using(var row=await q.ExecuteReaderAsync(token)) {
            if(!await row.ReadAsync(token) || row.GetString(2)=="Deleted") throw new IOException("资源已被其他任务处理，请刷新资源结果。");
            if((row.IsDBNull(0)?null:row.GetString(0))!=item.Path || (row.IsDBNull(3)?(long?)null:row.GetInt64(3))!=item.OriginalMovieId) throw new IOException("资源归属或路径已改变，禁止清理。");
            if(item.Kind=="Metadata" && (row.IsDBNull(1) || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.GetString(1))))!=item.IdentityTicket)) throw new IOException("元数据存档身份已改变，禁止清理。");
        }
        q.CommandText="SELECT COUNT(*) FROM Movies WHERE Id=$movie";q.Parameters.AddWithValueSafe("$movie",item.OriginalMovieId??-1);
        if(Convert.ToInt64(await q.ExecuteScalarAsync(token))>0) throw new IOException("影片仍然有效，禁止清理关联资源。");
        if(item.Path is not null && await HasResourceReferenceAsync(db,tx,item.Path,token)) throw new IOException("资源出现新的共享引用，禁止清理。");
    }

    private static async Task SaveOrphanReceiptAsync(SqliteConnection db,SqliteTransaction tx,long taskId,int total,IReadOnlyList<OrphanCleanupItem> results,CancellationToken token)
    {
        await using var q=db.CreateCommand();q.Transaction=tx;
        int success=results.Count(r=>r.Status=="Success"),failed=results.Count-success;
        q.CommandText="UPDATE Tasks SET ResultJson=$result,CompletedItems=$done,Progress=$progress,ResultSummary=$summary,UpdatedAt=$at WHERE Id=$id";
        q.Parameters.AddWithValueSafe("$result",JsonSerializer.Serialize(new OrphanCleanupResult(total,success,failed,results)));
        q.Parameters.AddWithValueSafe("$done",results.Count);q.Parameters.AddWithValueSafe("$progress",total==0?100:100d*results.Count/total);
        q.Parameters.AddWithValueSafe("$summary",$"资源清理：{success} 成功，{failed} 失败，{Math.Max(0,total-results.Count)} 剩余；并发上限 6。");
        q.Parameters.AddWithValueSafe("$at",Now());q.Parameters.AddWithValueSafe("$id",taskId);await q.ExecuteNonQueryAsync(token);
    }

    private static readonly HashSet<string> AutoCleanManagedVisualKinds = new(StringComparer.OrdinalIgnoreCase) {
        "Screenshot", "Preview", "GIF", "Poster", "Fanart", "BigPic", "ExtraPic", "Thumbnail", "WallCrop",
        "GeneratedCover", "GeneratedCard", "Image", "Cache", "NFO", "Subtitle",
        "Avatar", "ActorAvatar", "Actress", "ManualStill", "Backdrop", "Cover", "Clearlogo", "Disc", "MetadataFile"
    };

    private static readonly HashSet<string> ManagedSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".srt", ".ass", ".ssa", ".vtt"
    };

    private static readonly HashSet<string> ReservedManagedTopDirectories = new(StringComparer.OrdinalIgnoreCase) {
        "Actors", "Actresses", "WallCrops", "Cache", "Thumbnails", "Nfo", ".lmm-cache", ".lmm-temp"
    };

    private long externalCleanupSeq;

    internal void ScheduleExternalDeletedMovieCleanup(IReadOnlyList<long> deletedMovieIds)
    {
        if (!autoCleanupManagedResources || deletedMovieIds.Count == 0 || postDeleteShutdown.IsCancellationRequested)
            return;
        long[] ids = deletedMovieIds.Distinct().Where(id => id > 0).ToArray();
        if (ids.Length == 0) return;
        long key = Interlocked.Decrement(ref externalCleanupSeq);
        ScheduleManagedResourceCleanup(key, ids);
    }

    private void ScheduleManagedResourceCleanup(
        long taskId,
        long[] deletedMovieIds,
        Task? startAfter = null,
        IReadOnlyDictionary<long, string>? deletedMovieCodes = null)
    {
        if (!autoCleanupManagedResources || deletedMovieIds.Length == 0 || postDeleteShutdown.IsCancellationRequested)
            return;
        Task cleanupTask = Task.Run(async () => {
            try {
                if (startAfter is not null) await startAfter;
                await CleanupDeletedMovieManagedResourcesAsync(deletedMovieIds, postDeleteShutdown.Token, deletedMovieCodes);
            } catch (OperationCanceledException) {
            } catch (Exception error) {
                Console.Error.WriteLine($"Post-delete managed cleanup failed for task {taskId}: {error.Message}");
            }
        });
        postDeleteCleanups[taskId] = cleanupTask;
        _ = cleanupTask.ContinueWith(_ => postDeleteCleanups.TryRemove(new KeyValuePair<long, Task>(taskId, cleanupTask)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<IReadOnlyList<string>> ResolveManagedVisualRootsAsync(CancellationToken token)
    {
        var roots = new List<string>(2);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void AddRoot(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try {
                string full = Path.GetFullPath(candidate.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.Length > 0 && seen.Add(full)) roots.Add(full);
            } catch { /* ignore invalid path */ }
        }
        AddRoot(orphanImageRoot);
        if (mediaStorageResolver is not null) {
            try {
                MediaStorageSettingsDto settings = await mediaStorageResolver.GetSettingsAsync(token);
                AddRoot(settings.RootPath);
            } catch (OperationCanceledException) { throw; }
            catch { /* settings table/config unavailable in lightweight tests */ }
        }
        return roots;
    }

    private static bool IsPathInsideAnyManagedRoot(string? path, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || roots.Count == 0) return false;
        try {
            string full = Path.GetFullPath(path);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string root in roots) {
                if (full.StartsWith(root + Path.DirectorySeparatorChar, cmp)
                    || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar && full.StartsWith(root + Path.AltDirectorySeparatorChar, cmp)))
                    return true;
            }
        } catch {
            return false;
        }
        return false;
    }

    private static void TryPruneEmptyManagedDirectories(string deletedFilePath, IReadOnlyList<string> managedRoots)
    {
        try {
            string fullFile = Path.GetFullPath(deletedFilePath);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string? matchingRoot = managedRoots
                .Where(root => fullFile.StartsWith(root + Path.DirectorySeparatorChar, cmp)
                    || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar && fullFile.StartsWith(root + Path.AltDirectorySeparatorChar, cmp)))
                .OrderByDescending(root => root.Length)
                .FirstOrDefault();
            if (matchingRoot is null) return;

            string? dir = Path.GetDirectoryName(fullFile);
            while (!string.IsNullOrEmpty(dir)) {
                string normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normalizedDir, matchingRoot, cmp)) break;
                if (!normalizedDir.StartsWith(matchingRoot + Path.DirectorySeparatorChar, cmp)
                    && (Path.AltDirectorySeparatorChar == Path.DirectorySeparatorChar || !normalizedDir.StartsWith(matchingRoot + Path.AltDirectorySeparatorChar, cmp)))
                    break;
                string? parent = Path.GetDirectoryName(normalizedDir)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string leafName = Path.GetFileName(normalizedDir);
                if (string.Equals(parent, matchingRoot, cmp) && ReservedManagedTopDirectories.Contains(leafName))
                    break;
                if (Directory.Exists(normalizedDir) && !Directory.EnumerateFileSystemEntries(normalizedDir).Any()) {
                    Directory.Delete(normalizedDir, recursive: false);
                    dir = parent;
                    continue;
                }
                break;
            }
        } catch { /* best-effort empty folder cleanup inside MediaStorage only */ }
    }

    private static string SafeManagedFolderSegment(string value)
    {
        string clean = string.Concat((value ?? string.Empty).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).Trim();
        while (clean.EndsWith('.') || clean.EndsWith(' ')) clean = clean[..^1];
        return string.IsNullOrWhiteSpace(clean) ? "unknown" : clean;
    }

    private static string? TryExtractTopMovieFolderUnderManagedRoots(string filePath, IReadOnlyList<string> managedRoots)
    {
        try {
            string full = Path.GetFullPath(filePath);
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string? matchingRoot = managedRoots
                .Where(root => full.StartsWith(root + Path.DirectorySeparatorChar, cmp)
                    || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar && full.StartsWith(root + Path.AltDirectorySeparatorChar, cmp)))
                .OrderByDescending(root => root.Length)
                .FirstOrDefault();
            if (matchingRoot is null) return null;
            string relative = Path.GetRelativePath(matchingRoot, full);
            int sepIndex = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            if (sepIndex <= 0) return null;
            string top = relative[..sepIndex];
            if (ReservedManagedTopDirectories.Contains(top) || top.StartsWith("MOVIE-", StringComparison.OrdinalIgnoreCase))
                return null;
            return top;
        } catch {
            return null;
        }
    }

    internal async Task CleanupDeletedMovieManagedResourcesAsync(
        long[] deletedMovieIds,
        CancellationToken token,
        IReadOnlyDictionary<long, string>? deletedMovieCodes = null)
    {
        long[] distinctMovieIds = deletedMovieIds.Distinct().Where(id => id > 0).ToArray();
        if (distinctMovieIds.Length == 0) return;
        IReadOnlyList<string> managedRoots = await ResolveManagedVisualRootsAsync(token);
        if (managedRoots.Count == 0) return;

        var candidates = new List<(long Id, long OriginalMovieId, string Kind, string Path)>();
        var metadataCandidates = new List<(long Id, long OriginalMovieId)>();
        var protectedIds = new HashSet<long>();
        var protectedPathSet = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var existingMovies = new HashSet<long>();
        var referencedPaths = new HashSet<string>(StringComparer.Ordinal);
        var liveMovieCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using (SqliteConnection read = await OpenAsync(SqliteOpenMode.ReadOnly, token)) {
            if (!await HasTableAsync(read, "RetainedResources", token)) return;
            foreach (long[] idChunk in distinctMovieIds.Chunk(400)) {
                await using var q = read.CreateCommand();
                q.CommandText = """
                    SELECT Id, OriginalMovieId, Kind, Path
                      FROM RetainedResources
                     WHERE OriginalMovieId IN (SELECT value FROM json_each($movieIds))
                       AND Classification <> 'Deleted'
                    """;
                q.Parameters.AddWithValueSafe("$movieIds", JsonSerializer.Serialize(idChunk));
                await using var rows = await q.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token)) {
                    if (rows.IsDBNull(1) || rows.IsDBNull(2)) continue;
                    long id = rows.GetInt64(0);
                    long origMovieId = rows.GetInt64(1);
                    string kind = rows.GetString(2);
                    if (string.Equals(kind, "Metadata", StringComparison.OrdinalIgnoreCase)) {
                        metadataCandidates.Add((id, origMovieId));
                        continue;
                    }
                    if (rows.IsDBNull(3)) continue;
                    string path = rows.GetString(3);
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    if (!AutoCleanManagedVisualKinds.Contains(kind) || !IsPathInsideAnyManagedRoot(path, managedRoots)) continue;
                    candidates.Add((id, origMovieId, kind, path));
                }
            }

            // Also sweep unreferenced actor avatar/thumbnail resources retained when system actors became empty during movie deletion.
            await using (var aq = read.CreateCommand()) {
                aq.CommandText = """
                    SELECT Id, Kind, Path
                      FROM RetainedResources
                     WHERE OriginalMovieId IS NULL
                       AND Kind IN ('ActorAvatar', 'Avatar', 'Actress', 'Thumbnail')
                       AND Classification <> 'Deleted'
                       AND Path IS NOT NULL AND trim(Path) <> ''
                     ORDER BY Id DESC
                     LIMIT 500
                    """;
                await using var arows = await aq.ExecuteReaderAsync(token);
                while (await arows.ReadAsync(token)) {
                    long id = arows.GetInt64(0);
                    string kind = arows.GetString(1);
                    string path = arows.GetString(2);
                    if (IsPathInsideAnyManagedRoot(path, managedRoots))
                        candidates.Add((id, 0L, kind, path));
                }
            }

            foreach (long[] movieChunk in distinctMovieIds.Chunk(500)) {
                await using var mq = read.CreateCommand();
                mq.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
                mq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieChunk));
                await using var mrows = await mq.ExecuteReaderAsync(token);
                while (await mrows.ReadAsync(token)) existingMovies.Add(mrows.GetInt64(0));
            }

            long[] resourceIdsToCheck = candidates.Select(c => c.Id).Concat(metadataCandidates.Select(m => m.Id)).Distinct().ToArray();
            foreach (long[] resChunk in resourceIdsToCheck.Chunk(500)) {
                await using var pq = read.CreateCommand();
                pq.CommandText = "SELECT ResourceId FROM DeleteProtections WHERE ResourceId IN (SELECT value FROM json_each($ids))";
                pq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(resChunk));
                await using var prows = await pq.ExecuteReaderAsync(token);
                while (await prows.ReadAsync(token)) if (!prows.IsDBNull(0)) protectedIds.Add(prows.GetInt64(0));
            }

            if (await HasTableAsync(read, "DeleteProtectedPaths", token)) {
                await using var dpp = read.CreateCommand();
                dpp.CommandText = "SELECT Path FROM DeleteProtectedPaths WHERE Path IS NOT NULL";
                await using var dprows = await dpp.ExecuteReaderAsync(token);
                while (await dprows.ReadAsync(token)) if (!dprows.IsDBNull(0)) protectedPathSet.Add(dprows.GetString(0));
            }

            foreach (string[] pathChunk in candidates.Select(c => c.Path).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Chunk(400)) {
                foreach (string hit in await FindReferencedPathsAsync(read, null, pathChunk, token))
                    referencedPaths.Add(hit);
            }

            var candidateNormalizedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (deletedMovieCodes is not null) {
                foreach (long id in distinctMovieIds) {
                    if (existingMovies.Contains(id)) continue;
                    if (deletedMovieCodes.TryGetValue(id, out string? rawCode)) {
                        string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(rawCode);
                        if (normalized.Length > 0) candidateNormalizedCodes.Add(normalized);
                    }
                }
            }
            foreach (var c in candidates) {
                if (existingMovies.Contains(c.OriginalMovieId)) continue;
                string? top = TryExtractTopMovieFolderUnderManagedRoots(c.Path, managedRoots);
                if (!string.IsNullOrWhiteSpace(top)) candidateNormalizedCodes.Add(top);
            }

            foreach (string[] codeChunk in candidateNormalizedCodes.Chunk(400)) {
                await using var cq = read.CreateCommand();
                cq.CommandText = "SELECT DISTINCT upper(trim(COALESCE(Code,''))) FROM Movies WHERE upper(trim(COALESCE(Code,''))) IN (SELECT value FROM json_each($codes))";
                cq.Parameters.AddWithValueSafe("$codes", JsonSerializer.Serialize(codeChunk));
                await using var crows = await cq.ExecuteReaderAsync(token);
                while (await crows.ReadAsync(token)) {
                    if (!crows.IsDBNull(0)) {
                        string liveCode = crows.GetString(0);
                        if (!string.IsNullOrWhiteSpace(liveCode)) liveMovieCodes.Add(liveCode);
                    }
                }
            }
        }

        var safeToDelete = new List<(long Id, string Path)>(candidates.Count);
        foreach (var candidate in candidates) {
            bool isProtected = protectedIds.Contains(candidate.Id)
                || (protectedPathSet.Count > 0 && MediaMutationGuard.Aliases(candidate.Path).Any(protectedPathSet.Contains));
            if (isProtected || existingMovies.Contains(candidate.OriginalMovieId) || referencedPaths.Contains(ReferenceKey(candidate.Path)))
                continue;
            safeToDelete.Add((candidate.Id, candidate.Path));
        }

        var cleaned = new List<(long Id, string Path)>(safeToDelete.Count);
        foreach (var item in safeToDelete) {
            token.ThrowIfCancellationRequested();
            try {
                if (!File.Exists(item.Path)) {
                    cleaned.Add(item);
                    continue;
                }
                var info = new FileInfo(item.Path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) continue;
                File.Delete(item.Path);
                TryPruneEmptyManagedDirectories(item.Path, managedRoots);
                cleaned.Add(item);
            } catch (OperationCanceledException) { throw; }
            catch {
                // Leave row in RetainedResources for Orphan Scan fallback.
            }
        }

        // Clean up managed subtitles under <MediaStorage>/<MovieFolder>/subtitles/ for deleted movies.
        var candidateFolderMap = new Dictionary<long, HashSet<string>>();
        foreach (long id in distinctMovieIds) {
            if (existingMovies.Contains(id)) continue;
            var folders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) {
                $"MOVIE-{id}"
            };
            if (deletedMovieCodes is not null && deletedMovieCodes.TryGetValue(id, out string? rawCode)) {
                string normalized = MetadataNamingPolicy.NormalizeMovieNumberOrEmpty(rawCode);
                if (normalized.Length > 0 && !liveMovieCodes.Contains(normalized))
                    folders.Add(SafeManagedFolderSegment(normalized));
            }
            candidateFolderMap[id] = folders;
        }
        foreach (var c in candidates) {
            if (!candidateFolderMap.TryGetValue(c.OriginalMovieId, out var folders)) continue;
            string? top = TryExtractTopMovieFolderUnderManagedRoots(c.Path, managedRoots);
            if (!string.IsNullOrWhiteSpace(top) && !liveMovieCodes.Contains(top))
                folders.Add(top);
        }

        var scannedSubtitleDirs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach ((long _, HashSet<string> folders) in candidateFolderMap) {
            foreach (string root in managedRoots) {
                foreach (string folder in folders) {
                    token.ThrowIfCancellationRequested();
                    // Managed subtitles may still sit in the legacy "subtitles" subdir or,
                    // since the Emby layout, directly beside the movie resources.
                    foreach (string subDir in new[] { Path.Combine(root, folder, "subtitles"), Path.Combine(root, folder) }) {
                        string fullSubDir;
                        try { fullSubDir = Path.GetFullPath(subDir); }
                        catch { continue; }
                        if (!scannedSubtitleDirs.Add(fullSubDir) || !Directory.Exists(fullSubDir)) continue;
                        try {
                            var dirInfo = new DirectoryInfo(fullSubDir);
                            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            foreach (FileInfo file in dirInfo.EnumerateFiles()) {
                                token.ThrowIfCancellationRequested();
                                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null) continue;
                                if (!ManagedSubtitleExtensions.Contains(file.Extension)) continue;
                                if (protectedPathSet.Count > 0 && MediaMutationGuard.Aliases(file.FullName).Any(protectedPathSet.Contains))
                                    continue;
                                try {
                                    File.Delete(file.FullName);
                                } catch (OperationCanceledException) { throw; }
                                catch { }
                            }
                            TryPruneEmptyManagedDirectories(Path.Combine(fullSubDir, ".prune"), managedRoots);
                        } catch (OperationCanceledException) { throw; }
                        catch { }
                    }
                }
            }
        }

        long[] cleanedMetadataIds = metadataCandidates
            .Where(m => !protectedIds.Contains(m.Id) && !existingMovies.Contains(m.OriginalMovieId))
            .Select(m => m.Id)
            .Distinct()
            .ToArray();

        if (cleaned.Count == 0 && cleanedMetadataIds.Length == 0) return;

        await SqliteBusyRetry.ExecuteAsync(async retryToken => {
            await using SqliteConnection db = await OpenAsync(SqliteOpenMode.ReadWrite, retryToken);
            await using SqliteTransaction tx = db.BeginTransaction(deferred: false);
            var lateRefs = new HashSet<string>(StringComparer.Ordinal);
            foreach (string[] pathChunk in cleaned.Select(c => c.Path).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Chunk(400)) {
                foreach (string hit in await FindReferencedPathsAsync(db, tx, pathChunk, retryToken))
                    lateRefs.Add(hit);
            }
            long[] finalIds = cleaned
                .Where(c => !lateRefs.Contains(ReferenceKey(c.Path)))
                .Select(c => c.Id)
                .Concat(cleanedMetadataIds)
                .Distinct()
                .ToArray();
            if (finalIds.Length > 0) {
                string at = Now();
                foreach (long[] idChunk in finalIds.Chunk(500)) {
                    await using var upd = db.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = """
                        UPDATE RetainedResources SET Classification='Deleted', MetadataJson=NULL, UpdatedAt=$at
                         WHERE Id IN (SELECT value FROM json_each($ids));
                        DELETE FROM OrphanResourceScanItems
                         WHERE ResourceId IN (SELECT value FROM json_each($ids));
                        """;
                    upd.Parameters.AddWithValueSafe("$at", at);
                    upd.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
                    await upd.ExecuteNonQueryAsync(retryToken);
                }
                await MarkOrphanScanStaleAsync(db, tx, retryToken);
            }
            await tx.CommitAsync(retryToken);
        }, token, maxAttempts: 4);
    }

    internal static async Task<(int DeletedFiles, int RetainedFallback)> CleanupManagedPathsImmediateAsync(
        string databasePath,
        string? orphanImageRoot,
        MediaStoragePathResolver? mediaStorageResolver,
        IReadOnlyList<string> candidatePaths,
        CancellationToken token = default)
    {
        if (candidatePaths.Count == 0 || string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            return (0, 0);

        StringComparer pathCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        StringComparison pathStrCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string[] distinctPaths = candidatePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(pathCmp).ToArray();
        if (distinctPaths.Length == 0) return (0, 0);

        var roots = new List<string>(2);
        var seenRoots = new HashSet<string>(pathCmp);
        void AddRoot(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try {
                string full = Path.GetFullPath(candidate.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (full.Length > 0 && seenRoots.Add(full)) roots.Add(full);
            } catch { }
        }
        AddRoot(orphanImageRoot);
        if (mediaStorageResolver is not null) {
            try {
                MediaStorageSettingsDto dto = await mediaStorageResolver.GetSettingsAsync(token);
                AddRoot(dto.RootPath);
            } catch (OperationCanceledException) { throw; }
            catch { }
        }
        if (roots.Count == 0) return (0, distinctPaths.Length);

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var protectedPaths = new HashSet<string>(pathCmp);
        await using (SqliteConnection read = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadOnly, token)) {
            foreach (string[] chunk in distinctPaths.Chunk(400)) {
                foreach (string hit in await FindReferencedPathsAsync(read, null, chunk, token))
                    referenced.Add(hit);
            }
            if (await HasTableAsync(read, "DeleteProtectedPaths", token)) {
                await using var dp = read.CreateCommand();
                dp.CommandText = "SELECT Path FROM DeleteProtectedPaths WHERE Path IS NOT NULL";
                await using var dpr = await dp.ExecuteReaderAsync(token);
                while (await dpr.ReadAsync(token)) if (!dpr.IsDBNull(0)) protectedPaths.Add(dpr.GetString(0));
            }
        }

        int deletedCount = 0;
        var deletedKeys = new List<string>(distinctPaths.Length);
        var retainedFallback = new List<string>();
        foreach (string path in distinctPaths) {
            token.ThrowIfCancellationRequested();
            if (!IsPathInsideAnyManagedRoot(path, roots)) continue;
            if (referenced.Contains(ReferenceKey(path))) continue;
            if (protectedPaths.Count > 0 && MediaMutationGuard.Aliases(path).Any(protectedPaths.Contains)) {
                retainedFallback.Add(path);
                continue;
            }
            try {
                if (!File.Exists(path)) {
                    deletedKeys.Add(ReferenceKey(path));
                    continue;
                }
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) {
                    retainedFallback.Add(path);
                    continue;
                }
                File.Delete(path);
                TryPruneEmptyManagedDirectories(path, roots);
                deletedCount++;
                deletedKeys.Add(ReferenceKey(path));
            } catch (OperationCanceledException) { throw; }
            catch {
                retainedFallback.Add(path);
            }
        }

        if (deletedKeys.Count > 0) {
            await SqliteBusyRetry.ExecuteAsync(async retryToken => {
                await using SqliteConnection db = await SqlitePriority.OpenAsync(databasePath, SqliteOpenMode.ReadWrite, retryToken);
                if (!await HasTableAsync(db, "RetainedResources", retryToken)) return;
                await using SqliteTransaction tx = db.BeginTransaction(deferred: false);
                string at = Now();
                foreach (string[] keyChunk in deletedKeys.Chunk(400)) {
                    await using var upd = db.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE RetainedResources SET Classification='Deleted', MetadataJson=NULL, UpdatedAt=$at WHERE PathKey IN (SELECT value FROM json_each($keys))";
                    upd.Parameters.AddWithValueSafe("$at", at);
                    upd.Parameters.AddWithValueSafe("$keys", JsonSerializer.Serialize(keyChunk));
                    await upd.ExecuteNonQueryAsync(retryToken);
                }
                await tx.CommitAsync(retryToken);
            }, token, maxAttempts: 4);
        }

        return (deletedCount, retainedFallback.Count);
    }
}
