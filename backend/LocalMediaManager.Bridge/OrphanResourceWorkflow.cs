using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record OrphanResourceSummary(string Status,long? TaskId,string? CompletedAt,long Total,long Confirmed,long Possible,long Unknown,long EstimatedBytes,bool Stale,long Missing=0,long Referenced=0);
public sealed record OrphanResourceItem(long Id,long? OriginalMovieId,string Kind,string? Path,long Size,string Classification,string Reason,string? IdentityTicket,string? MetadataJson);
public sealed record OrphanResourcePage(IReadOnlyList<OrphanResourceItem> Items,long Total,int Limit,int Offset);
public sealed record OrphanCleanCommand(IReadOnlyList<long> ResourceIds, bool AllMatching = false,
    string? Kind = null, IReadOnlyList<long>? ExcludedIds = null, bool AllowControlledPossible = false,
    bool IncludeAllActionable = false);
public sealed record OrphanCleanConfirm(string ConfirmationToken,int ConfirmCount);
public sealed record OrphanCleanPreview(string ConfirmationToken,long EstimatedBytes,IReadOnlyList<OrphanResourceItem> Items);
public sealed record OrphanMissingCleanCommand(IReadOnlyList<long> ResourceIds, bool AllMatching = false,
    string? Kind = null, IReadOnlyList<long>? ExcludedIds = null, string? Classification = null);
public sealed record OrphanMissingCleanResult(int Cleaned, int Skipped, string Message);
internal sealed record OrphanTaskPayload(string Mode,IReadOnlyList<OrphanResourceItem> Items);

public sealed partial class SafeDeleteWorkflowService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,(DateTimeOffset Expires,OrphanResourceItem[] Items)> orphanGrants = new();

    public async Task<TaskDto> ReadOrphanTaskAsync(long id,CancellationToken token=default)
    {
        await using var db=await OpenAsync(SqliteOpenMode.ReadOnly,token);
        await using var q=db.CreateCommand();
        q.CommandText="SELECT TaskType,Status,Progress,TotalItems,CompletedItems,ErrorMessage,CreatedAt,StartedAt,CompletedAt,Stage,RetryCount,ResultSummary FROM Tasks WHERE Id=$id AND TaskType IN ('OrphanResourceScan','DeleteResources')";
        q.Parameters.AddWithValueSafe("$id",id);
        await using var r=await q.ExecuteReaderAsync(token);
        if(!await r.ReadAsync(token)) throw new KeyNotFoundException("资源任务不存在。");
        string? Text(int n)=>r.IsDBNull(n)?null:r.GetString(n);
        return new(id,r.GetString(0),r.GetString(1),r.GetString(0),r.GetDouble(2),r.GetInt64(3),r.GetInt64(4),Text(5),r.GetString(6),Text(7),Text(8),Text(9),null,r.GetInt64(10),null,Text(11));
    }

    public async Task<OrphanResourceSummary> OrphanSummaryAsync(CancellationToken token = default)
    {
        await using var db=await OpenAsync(SqliteOpenMode.ReadOnly,token);
        string status;
        long? taskId;
        string? completedAt;
        long total, confirmed, possible, unknown, estimatedBytes;
        bool stale;
        await using (var q=db.CreateCommand()) {
            q.CommandText="SELECT Status,LastTaskId,CompletedAt,Total,Confirmed,Possible,Unknown,EstimatedBytes,IsStale FROM OrphanResourceScan WHERE Id=1";
            await using var r=await q.ExecuteReaderAsync(token);
            if(!await r.ReadAsync(token)) throw new InvalidOperationException("孤立资源检查结构尚未初始化。");
            status=r.GetString(0); taskId=r.IsDBNull(1)?null:r.GetInt64(1); completedAt=r.IsDBNull(2)?null:r.GetString(2);
            total=r.GetInt64(3); confirmed=r.GetInt64(4); possible=r.GetInt64(5); unknown=r.GetInt64(6);
            estimatedBytes=r.GetInt64(7); stale=r.GetInt64(8)!=0;
        }
        long missing = 0, referenced = 0;
        await using (var counts = db.CreateCommand()) {
            counts.CommandText = """
                SELECT COALESCE(SUM(CASE WHEN s.Classification='Missing' THEN 1 ELSE 0 END),0),
                       COALESCE(SUM(CASE WHEN s.Classification='Referenced' THEN 1 ELSE 0 END),0)
                  FROM OrphanResourceScanItems s
                  JOIN RetainedResources r ON r.Id=s.ResourceId
                 WHERE s.ScanTaskId=(SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id=1)
                   AND r.Classification<>'Deleted'
                """;
            await using var cr = await counts.ExecuteReaderAsync(token);
            if (await cr.ReadAsync(token)) {
                missing = cr.GetInt64(0);
                referenced = cr.GetInt64(1);
            }
        }
        return new(status, taskId, completedAt, total, confirmed, possible, unknown, estimatedBytes, stale, missing, referenced);
    }

    public async Task<OrphanResourcePage> OrphanPageAsync(string? kind,string? classification,int limit,int offset,CancellationToken token=default)
    {
        limit=Math.Clamp(limit,1,200); offset=Math.Max(0,offset);
        await using var db=await OpenAsync(SqliteOpenMode.ReadOnly,token);
        string filter="s.ScanTaskId=(SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id=1) AND r.Classification<>'Deleted'";
        if(!string.IsNullOrWhiteSpace(kind) && kind!="all") filter+=" AND r.Kind=$kind";
        if(!string.IsNullOrWhiteSpace(classification) && classification!="all") {
            if(string.Equals(classification,"actionable",StringComparison.OrdinalIgnoreCase))
                filter+=" AND s.Classification IN ('Confirmed','Possible','Unknown')";
            else
                filter+=" AND s.Classification=$classification";
        }
        await using var q=db.CreateCommand();
        q.Parameters.AddWithValueSafe("$kind",kind??"all");q.Parameters.AddWithValueSafe("$classification",classification??"all");
        q.CommandText=$"SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE {filter}";
        long total=Convert.ToInt64(await q.ExecuteScalarAsync(token));
        q.CommandText=$"SELECT r.Id,r.OriginalMovieId,r.Kind,r.Path,s.Size,s.Classification,s.Reason,s.IdentityTicket,r.MetadataJson FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE {filter} ORDER BY r.Id LIMIT $limit OFFSET $offset";
        q.Parameters.AddWithValueSafe("$limit",limit);q.Parameters.AddWithValueSafe("$offset",offset);
        var items=new List<OrphanResourceItem>();
        await using var rows=await q.ExecuteReaderAsync(token);
        while(await rows.ReadAsync(token)) items.Add(ReadOrphan(rows));
        return new(items,total,limit,offset);
    }

    private static OrphanResourceItem ReadOrphan(SqliteDataReader r) => new(r.GetInt64(0),r.IsDBNull(1)?null:r.GetInt64(1),r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.GetInt64(4),r.GetString(5),r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.IsDBNull(8)?null:r.GetString(8));

    public async Task<SafeDeleteLaunchResult> StartOrphanScanAsync(CancellationToken token=default)
    {
        await using var db=await OpenAsync(SqliteOpenMode.ReadWrite,token);
        await using var tx=db.BeginTransaction(deferred:false);
        await using var q=db.CreateCommand();q.Transaction=tx;
        q.CommandText="SELECT COUNT(*) FROM Tasks WHERE TaskType='OrphanResourceScan' AND Status IN ('Pending','Running','Paused')";
        if(Convert.ToInt64(await q.ExecuteScalarAsync(token))>0) throw new InvalidOperationException("已有资源扫描任务，请查看任务中心。");
        q.CommandText="INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt) VALUES('OrphanResourceScan','Pending','Pending',0,0,0,$payload,$at,$at); SELECT last_insert_rowid()";
        q.Parameters.AddWithValueSafe("$payload",JsonSerializer.Serialize(new OrphanTaskPayload("orphan-scan",[])));q.Parameters.AddWithValueSafe("$at",Now());
        long id=Convert.ToInt64(await q.ExecuteScalarAsync(token));
        q.CommandText="UPDATE OrphanResourceScan SET Status='Pending',LastTaskId=$id,IsStale=1 WHERE Id=1";q.Parameters.AddWithValueSafe("$id",id);
        await q.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);
        TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        return new(id,"Pending",0,"孤立资源扫描已受理，首页读取快照，不自动全盘扫描。");
    }

    public async Task<OrphanCleanPreview> PreviewOrphanCleanAsync(OrphanCleanCommand command,CancellationToken token=default)
    {
        var summary=await OrphanSummaryAsync(token);
        if(summary.CompletedAt is null) throw new InvalidOperationException("扫描结果需要更新，请先完成一次资源扫描。");
        var plans=new List<OrphanResourceItem>();
        IReadOnlyList<string> managedRoots = (command.AllowControlledPossible || command.IncludeAllActionable)
            ? await ResolveManagedVisualRootsAsync(token)
            : [];
        await using var db=await OpenAsync(SqliteOpenMode.ReadOnly,token);
        long[] ids;
        if(command.AllMatching) {
            if(command.ResourceIds.Count>0) throw new ArgumentException("全选当前结果时不能同时提交单独选择的资源。");
            long[] excluded=(command.ExcludedIds??[]).Distinct().Where(id=>id>0).ToArray();
            string classFilter = command.IncludeAllActionable
                ? "s.Classification IN ('Confirmed','Possible','Unknown')"
                : "s.Classification=$targetClass";
            string targetClass = command.AllowControlledPossible ? "Possible" : "Confirmed";
            await using var all=db.CreateCommand();
            all.CommandText=$"SELECT r.Id,r.Path,s.Classification FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=(SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id=1) AND {classFilter} AND r.Classification<>'Deleted' AND ($kind='' OR r.Kind=$kind) AND r.Id NOT IN (SELECT value FROM json_each($excluded)) ORDER BY r.Id";
            all.Parameters.AddWithValueSafe("$targetClass", targetClass);
            all.Parameters.AddWithValueSafe("$kind",command.Kind??"");
            all.Parameters.AddWithValueSafe("$excluded",JsonSerializer.Serialize(excluded));
            var matching=new List<long>();
            await using var rows=await all.ExecuteReaderAsync(token);
            while(await rows.ReadAsync(token)) {
                string? candidatePath = rows.IsDBNull(1) ? null : rows.GetString(1);
                string rowClass = rows.GetString(2);
                if (command.IncludeAllActionable) {
                    if (rowClass == "Possible" && !IsPathInsideAnyManagedRoot(candidatePath, managedRoots))
                        continue;
                    if (rowClass == "Unknown" && candidatePath is not null && !IsPathInsideAnyManagedRoot(candidatePath, managedRoots) && SafeFileExists(candidatePath))
                        continue;
                } else if (command.AllowControlledPossible && !IsPathInsideAnyManagedRoot(candidatePath, managedRoots)) {
                    continue;
                }
                matching.Add(rows.GetInt64(0));
            }
            ids=matching.ToArray();
        } else {
            ids=command.ResourceIds.Distinct().Where(id=>id>0).ToArray();
            if(ids.Length>500) throw new ArgumentException("单独选择最多 500 项；全选当前结果可覆盖全部已确认资源。");
        }
        if(ids.Length==0) throw new ArgumentException(
            command.IncludeAllActionable ? "当前没有可清理的孤立或遗留资源。" :
            command.AllowControlledPossible ? "当前筛选下没有位于受控图片目录内的可能孤立资源。" : "请选择至少 1 项已确认孤立资源。");
        string idsJson=JsonSerializer.Serialize(ids);
        var byId=new Dictionary<long,OrphanResourceItem>(ids.Length);
        await using(var q=db.CreateCommand()) {
            q.CommandText="SELECT r.Id,r.OriginalMovieId,r.Kind,r.Path,s.Size,s.Classification,s.Reason,s.IdentityTicket,r.MetadataJson FROM RetainedResources r JOIN OrphanResourceScanItems s ON s.ResourceId=r.Id WHERE r.Id IN (SELECT value FROM json_each($ids)) AND s.ScanTaskId=(SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id=1) AND r.Classification<>'Deleted'";
            q.Parameters.AddWithValueSafe("$ids",idsJson);
            await using var rows=await q.ExecuteReaderAsync(token);
            while(await rows.ReadAsync(token)) {
                var rowItem=ReadOrphan(rows);
                byId[rowItem.Id]=rowItem;
            }
        }
        var protectedIds=new HashSet<long>();
        await using(var pq=db.CreateCommand()) {
            pq.CommandText="SELECT ResourceId FROM DeleteProtections WHERE ResourceId IN (SELECT value FROM json_each($ids))";
            pq.Parameters.AddWithValueSafe("$ids",idsJson);
            await using var prows=await pq.ExecuteReaderAsync(token);
            while(await prows.ReadAsync(token)) if(!prows.IsDBNull(0)) protectedIds.Add(prows.GetInt64(0));
        }
        var unprotectedItems = new List<OrphanResourceItem>(ids.Length);
        foreach (long id in ids) {
            if (!byId.TryGetValue(id, out var item)) throw new InvalidOperationException("资源结果已改变，请重新扫描。");
            bool allowedControlledPossible = (command.AllowControlledPossible || command.IncludeAllActionable)
                && item.Classification == "Possible"
                && IsPathInsideAnyManagedRoot(item.Path, managedRoots);
            bool allowedActionableUnknown = command.IncludeAllActionable
                && item.Classification == "Unknown"
                && (item.Path is null || IsPathInsideAnyManagedRoot(item.Path, managedRoots) || !SafeFileExists(item.Path));
            if (item.Classification != "Confirmed" && !allowedControlledPossible && !allowedActionableUnknown)
                throw new InvalidOperationException("可能孤立或无法确认归属的资源不能自动清理。");
            if (protectedIds.Contains(id)) { plans.Add(item); continue; }
            unprotectedItems.Add(item);
        }

        if (unprotectedItems.Count > 0) {
            var fileItems = new List<OrphanResourceItem>(unprotectedItems.Count);
            foreach (OrphanResourceItem item in unprotectedItems) {
                if (item.Path is null) continue;
                if (!command.IncludeAllActionable || SafeFileExists(item.Path))
                    fileItems.Add(item);
            }

            using IDisposable globalAdmission = await MediaMutationGuard.AdmissionAsync(databasePath, false, token);
            await MediaMutationGuard.CheckCoreAsync(db, Path.GetFullPath(databasePath), null,
                fileItems.Select(i => i.Path!), token);

            long[] movieIds = unprotectedItems.Where(i => i.OriginalMovieId is > 0).Select(i => i.OriginalMovieId!.Value).Distinct().ToArray();
            var existingMovies = new HashSet<long>();
            if (movieIds.Length > 0) {
                await using var mq = db.CreateCommand();
                mq.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
                mq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieIds));
                await using var mrows = await mq.ExecuteReaderAsync(token);
                while (await mrows.ReadAsync(token)) existingMovies.Add(mrows.GetInt64(0));
            }
            HashSet<string> referencedPaths = await FindReferencedPathsAsync(db, null, unprotectedItems.Select(i => i.Path), token);

            foreach (OrphanResourceItem item in unprotectedItems) {
                if (item.Kind == "Metadata" && (item.MetadataJson is null || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.MetadataJson))) != item.IdentityTicket))
                    throw new IOException("元数据存档身份已改变，禁止清理。");
                if (item.OriginalMovieId.HasValue && existingMovies.Contains(item.OriginalMovieId.Value))
                    throw new IOException("影片仍然有效，禁止清理关联资源。");
                if (item.Path is not null && referencedPaths.Contains(ReferenceKey(item.Path)))
                    throw new IOException("资源出现新的共享引用，禁止清理。");
            }

            IReadOnlyDictionary<string, (PermanentFileIdentity? Identity, Exception? Error)>? inspected = null;
            if (fileItems.Count > 0) {
                if (permanentFiles is null) throw new PlatformNotSupportedException("受控文件能力未配置。");
                inspected = await permanentFiles.InspectBatchAsync(
                    fileItems.Select(i => (i.Path!, Math.Max(1L, i.OriginalMovieId ?? i.Id))).ToArray(),
                    token);
            }

            var inspectedKeys = fileItems.Select(i => i.Path!).ToHashSet(StringComparer.Ordinal);
            foreach (OrphanResourceItem item in unprotectedItems) {
                if (item.Path is not null && inspectedKeys.Contains(item.Path)) {
                    var (identity, error) = inspected![item.Path];
                    if (error is not null) throw error;
                    if (identity is null || identity.Ticket == "missing")
                        throw new IOException($"资源 #{item.Id} 已缺失或离线，请重新扫描。");
                    plans.Add(item with { IdentityTicket = identity.Ticket, Size = identity.Size });
                } else {
                    plans.Add(item with { IdentityTicket = item.Path is null ? item.IdentityTicket : null });
                }
            }
        }
        // A duplicate means retry the original confirmed task, including its
        // outstanding resources. Show that actual combined count in this one
        // confirmation; never replace the old plan or lose its receipts.
        var plannedIds=plans.Select(plan=>plan.Id).ToHashSet();
        await using(var existing=db.CreateCommand()) {
            existing.CommandText="SELECT PayloadJson,ResultJson FROM Tasks WHERE TaskType='DeleteResources' AND Status IN ('Pending','Running','Paused','Failed','Cancelled','CompletedWithErrors') ORDER BY Id";
            await using var rows=await existing.ExecuteReaderAsync(token);
            while(await rows.ReadAsync(token)) {
                var original=JsonSerializer.Deserialize<OrphanTaskPayload>(rows.GetString(0));
                var parsedResult=rows.IsDBNull(1)?null:JsonSerializer.Deserialize<OrphanCleanupResult>(rows.GetString(1));
                var succeeded=(parsedResult?.Items??[]).Where(item=>item.Status is "Success" or "Superseded").Select(item=>item.ResourceId).ToHashSet();
                var remaining=(original?.Items??[]).Where(item=>!succeeded.Contains(item.Id)).ToArray();
                if(!remaining.Any(item=>plannedIds.Contains(item.Id))) continue;
                foreach(var item in remaining) if(plannedIds.Add(item.Id)) plans.Add(item);
            }
        }
        foreach(var stale in orphanGrants.Where(p=>p.Value.Expires<DateTimeOffset.UtcNow).ToArray()) orphanGrants.TryRemove(stale.Key,out _);
        if(orphanGrants.Count>=100) throw new InvalidOperationException("资源确认过多，请稍后重试。");
        string nonce=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        orphanGrants[nonce]=(DateTimeOffset.UtcNow.AddMinutes(15),plans.ToArray());
        return new(nonce,plans.Sum(p=>p.Size),plans);
    }

    public async Task<SafeDeleteLaunchResult> ExecuteOrphanCleanAsync(OrphanCleanConfirm confirm,CancellationToken token=default)
    {
        if(!orphanGrants.TryRemove(confirm.ConfirmationToken,out var grant) || grant.Expires<DateTimeOffset.UtcNow || grant.Items.Length!=confirm.ConfirmCount) throw new UnauthorizedAccessException("清理确认已过期或数量不匹配。");
        await using var db=await OpenAsync(SqliteOpenMode.ReadWrite,token);
        await using var tx=db.BeginTransaction(deferred:false);
        var selected=grant.Items.Select(item=>item.Id).ToHashSet();
        await using(var completed=db.CreateCommand()) {
            completed.Transaction=tx;
            completed.CommandText="SELECT Id FROM RetainedResources WHERE Classification='Deleted' AND Id IN (SELECT value FROM json_each($ids))";
            completed.Parameters.AddWithValueSafe("$ids",JsonSerializer.Serialize(selected));
            await using var rows=await completed.ExecuteReaderAsync(token);
            while(await rows.ReadAsync(token)) selected.Remove(rows.GetInt64(0));
        }
        if(selected.Count==0) {
            await tx.CommitAsync(token);
            return new(0,"Completed",0,"所选资源已由原任务清理，无需重复提交。");
        }
        // Match outstanding resources, so a repeated request after partial success
        // can reuse the same task and its filesystem receipts.
        await using var q=db.CreateCommand();q.Transaction=tx;
        q.CommandText="SELECT Id,Status,PayloadJson,ResultJson FROM Tasks WHERE TaskType='DeleteResources' AND Status IN ('Pending','Running','Paused','Failed','Cancelled','CompletedWithErrors') ORDER BY (SELECT COUNT(*) FROM DeleteProtections dp WHERE dp.TaskId=Tasks.Id) DESC,Id";
        var candidates=new List<(long Id,string Status,OrphanTaskPayload Plan,HashSet<long> Remaining)>();
        await using(var rows=await q.ExecuteReaderAsync(token)) {
            while(await rows.ReadAsync(token)) {
                var plan=JsonSerializer.Deserialize<OrphanTaskPayload>(rows.GetString(2))??new("Execute",[]);
                var parsedResult=rows.IsDBNull(3)?null:JsonSerializer.Deserialize<OrphanCleanupResult>(rows.GetString(3));
                var succeeded=(parsedResult?.Items??[]).Where(item=>item.Status is "Success" or "Superseded").Select(item=>item.ResourceId).ToHashSet();
                candidates.Add((rows.GetInt64(0),rows.GetString(1),plan,(plan.Items??[]).Select(item=>item.Id).Where(id=>!succeeded.Contains(id)).ToHashSet()));
            }
        }
        var reused=new List<long>();
        foreach(var candidate in candidates.Where(c=>c.Remaining.Count>0 && c.Remaining.IsSubsetOf(selected))) {
            // Do not widen a new selection to unrelated unfinished resources.
            if(!candidate.Remaining.Any(selected.Contains)) continue;
            reused.Add(candidate.Id);
            selected.ExceptWith(candidate.Remaining);
            if(candidate.Status is "Failed" or "Cancelled" or "CompletedWithErrors") {
                if(IsExecuting(candidate.Id)) throw new InvalidOperationException("原清理任务正在安全结束，请稍后再试。");
                q.Parameters.Clear();q.CommandText="UPDATE Tasks SET Status='Pending',Stage='Pending',ErrorMessage=NULL,CompletedAt=NULL,CancellationRequested=0,RetryCount=RetryCount+1,UpdatedAt=$at WHERE Id=$id";
                q.Parameters.AddWithValueSafe("$id",candidate.Id);q.Parameters.AddWithValueSafe("$at",Now());await q.ExecuteNonQueryAsync(token);
            } else if(candidate.Status=="Paused") {
                q.Parameters.Clear();q.CommandText="UPDATE Tasks SET Status='Pending',Stage='Pending',UpdatedAt=$at WHERE Id=$id";
                q.Parameters.AddWithValueSafe("$id",candidate.Id);q.Parameters.AddWithValueSafe("$at",Now());await q.ExecuteNonQueryAsync(token);
            }
        }
        q.Parameters.Clear();q.CommandText="SELECT TaskId FROM DeleteProtections WHERE ResourceId IN (SELECT value FROM json_each($ids)) LIMIT 1";
        q.Parameters.AddWithValueSafe("$ids",JsonSerializer.Serialize(selected));
        object? owner=await q.ExecuteScalarAsync(token);
        if(owner is not null) throw new InvalidOperationException($"资源的任务归属在确认后发生变化（任务 #{owner}），请重新点击清理以自动复用原任务。");
        if(selected.Count>0) {
            q.Parameters.Clear();
            q.CommandText="INSERT INTO Tasks(TaskType,Status,Stage,Progress,TotalItems,CompletedItems,PayloadJson,CreatedAt,UpdatedAt) VALUES('DeleteResources','Pending','Pending',0,$total,0,$payload,$at,$at);SELECT last_insert_rowid()";
            q.Parameters.AddWithValueSafe("$total",selected.Count);q.Parameters.AddWithValueSafe("$payload",JsonSerializer.Serialize(new OrphanTaskPayload("orphan-clean",grant.Items.Where(i=>selected.Contains(i.Id)).ToArray())));q.Parameters.AddWithValueSafe("$at",Now());
            reused.Add(Convert.ToInt64(await q.ExecuteScalarAsync(token)));
        }
        await tx.CommitAsync(token);
        TaskQueueWakeup.Signal(TaskQueueWakeup.SafeDelete);
        return new(reused[0],"Pending",grant.Items.Length,$"已受理资源清理，复用或重试原任务，已成功资源自动跳过。") { TaskIds=reused };
    }

    public async Task<OrphanMissingCleanResult> CleanMissingOrphanHistoryAsync(OrphanMissingCleanCommand command, CancellationToken token = default)
    {
        string targetClassification = string.IsNullOrWhiteSpace(command.Classification)
            ? "Missing"
            : command.Classification.Trim();
        if (targetClassification is not ("Missing" or "Unknown"))
            throw new ArgumentException("历史记录清理仅支持“缺失或离线”或“无法确认归属”状态。");
        string label = targetClassification == "Unknown" ? "无法确认归属历史记录" : "缺失历史记录";

        var summary = await OrphanSummaryAsync(token);
        if (summary.CompletedAt is null)
            throw new InvalidOperationException("扫描结果需要更新，请先完成一次资源扫描。");

        await using var db = await OpenAsync(SqliteOpenMode.ReadWrite, token);
        await using var tx = db.BeginTransaction(deferred: false);

        var candidates = new List<(long Id, long? OriginalMovieId, string? Path)>();
        if (command.AllMatching) {
            if (command.ResourceIds.Count > 0)
                throw new ArgumentException("全选当前结果时不能同时提交单独选择的资源。");
            long[] excluded = (command.ExcludedIds ?? []).Distinct().Where(id => id > 0).ToArray();
            await using var q = db.CreateCommand();
            q.Transaction = tx;
            q.CommandText = """
                SELECT r.Id, r.OriginalMovieId, r.Path
                  FROM OrphanResourceScanItems s
                  JOIN RetainedResources r ON r.Id = s.ResourceId
                 WHERE s.ScanTaskId = (SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id = 1)
                   AND s.Classification = $targetClass
                   AND r.Classification <> 'Deleted'
                   AND ($kind = '' OR r.Kind = $kind)
                   AND r.Id NOT IN (SELECT value FROM json_each($excluded))
                 ORDER BY r.Id
                """;
            q.Parameters.AddWithValueSafe("$targetClass", targetClassification);
            q.Parameters.AddWithValueSafe("$kind", command.Kind ?? "");
            q.Parameters.AddWithValueSafe("$excluded", JsonSerializer.Serialize(excluded));
            await using var rows = await q.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                candidates.Add((rows.GetInt64(0), rows.IsDBNull(1) ? null : rows.GetInt64(1), rows.IsDBNull(2) ? null : rows.GetString(2)));
            }
        } else {
            long[] ids = command.ResourceIds.Distinct().Where(id => id > 0).ToArray();
            if (ids.Length == 0) throw new ArgumentException($"请选择至少 1 项{label}。");
            if (ids.Length > 500) throw new ArgumentException($"单独选择最多 500 项；全选当前结果可覆盖全部{label}。");
            var byId = new Dictionary<long, (long Id, long? OriginalMovieId, string? Path)>(ids.Length);
            await using var q = db.CreateCommand();
            q.Transaction = tx;
            q.CommandText = """
                SELECT r.Id, r.OriginalMovieId, r.Path
                  FROM OrphanResourceScanItems s
                  JOIN RetainedResources r ON r.Id = s.ResourceId
                 WHERE s.ScanTaskId = (SELECT CompletedTaskId FROM OrphanResourceScan WHERE Id = 1)
                   AND s.Classification = $targetClass
                   AND r.Classification <> 'Deleted'
                   AND r.Id IN (SELECT value FROM json_each($ids))
                """;
            q.Parameters.AddWithValueSafe("$targetClass", targetClassification);
            q.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(ids));
            await using var rows = await q.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) {
                long rid = rows.GetInt64(0);
                byId[rid] = (rid, rows.IsDBNull(1) ? null : rows.GetInt64(1), rows.IsDBNull(2) ? null : rows.GetString(2));
            }
            foreach (long id in ids) {
                if (!byId.TryGetValue(id, out var entry))
                    throw new InvalidOperationException($"所选记录不再处于可清理历史状态（{label}），请刷新后重试。");
                candidates.Add(entry);
            }
        }

        if (candidates.Count == 0) {
            await tx.CommitAsync(token);
            return new(0, 0, $"当前没有可清理的{label}。");
        }

        long[] candidateIds = candidates.Select(c => c.Id).ToArray();
        var protectedIds = new HashSet<long>();
        var staleProtectionKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (long[] idChunk in candidateIds.Chunk(500)) {
            await using var pq = db.CreateCommand();
            pq.Transaction = tx;
            pq.CommandText = """
                SELECT dp.ResourceId, dp.ProtectionKey, COALESCE(t.Status, ''), COALESCE(dp.BackupPath, '')
                  FROM DeleteProtections dp
                  LEFT JOIN Tasks t ON t.Id = dp.TaskId
                 WHERE dp.ResourceId IN (SELECT value FROM json_each($ids))
                """;
            pq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(idChunk));
            await using var prows = await pq.ExecuteReaderAsync(token);
            while (await prows.ReadAsync(token)) {
                if (prows.IsDBNull(0)) continue;
                long rid = prows.GetInt64(0);
                string protKey = prows.IsDBNull(1) ? string.Empty : prows.GetString(1);
                string taskStatus = prows.GetString(2);
                string backupPath = prows.GetString(3);
                bool isActiveStatus = taskStatus is "Pending" or "Running" or "Paused";
                bool hasLiveBackup = !string.IsNullOrWhiteSpace(backupPath) && SafeFileExists(backupPath);
                bool activeFence = targetClassification != "Unknown" || isActiveStatus || hasLiveBackup;
                if (activeFence) {
                    protectedIds.Add(rid);
                } else if (!string.IsNullOrEmpty(protKey)) {
                    staleProtectionKeys.Add(protKey);
                }
            }
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var protectedPathSet = new HashSet<string>(pathComparer);
        var candidateAliasSet = new HashSet<string>(pathComparer);
        foreach (var c in candidates) {
            if (!string.IsNullOrWhiteSpace(c.Path)) {
                foreach (string alias in MediaMutationGuard.Aliases(c.Path))
                    candidateAliasSet.Add(alias);
            }
        }
        if (await HasTableAsync(db, "DeleteProtectedPaths", token, tx)) {
            await using var dpp = db.CreateCommand();
            dpp.Transaction = tx;
            dpp.CommandText = """
                SELECT dpp.Path, dpp.ProtectionKey, COALESCE(t.Status, ''), COALESCE(dp.BackupPath, '')
                  FROM DeleteProtectedPaths dpp
                  JOIN DeleteProtections dp ON dp.ProtectionKey = dpp.ProtectionKey
                  LEFT JOIN Tasks t ON t.Id = dp.TaskId
                 WHERE dpp.Path IS NOT NULL
                """;
            await using var dprows = await dpp.ExecuteReaderAsync(token);
            while (await dprows.ReadAsync(token)) {
                if (dprows.IsDBNull(0)) continue;
                string protectedPath = dprows.GetString(0);
                string protKey = dprows.IsDBNull(1) ? string.Empty : dprows.GetString(1);
                string taskStatus = dprows.GetString(2);
                string backupPath = dprows.GetString(3);
                bool isActiveStatus = taskStatus is "Pending" or "Running" or "Paused";
                bool hasLiveBackup = !string.IsNullOrWhiteSpace(backupPath) && SafeFileExists(backupPath);
                bool activeFence = targetClassification != "Unknown" || isActiveStatus || hasLiveBackup;
                if (activeFence) {
                    protectedPathSet.Add(protectedPath);
                } else if (!string.IsNullOrEmpty(protKey) && candidateAliasSet.Contains(protectedPath)) {
                    staleProtectionKeys.Add(protKey);
                }
            }
        }

        if (staleProtectionKeys.Count > 0) {
            foreach (string[] keyChunk in staleProtectionKeys.Chunk(400)) {
                string keyJson = JsonSerializer.Serialize(keyChunk);
                if (await HasTableAsync(db, "DeleteProtectedPaths", token, tx)) {
                    await using var delPaths = db.CreateCommand();
                    delPaths.Transaction = tx;
                    delPaths.CommandText = "DELETE FROM DeleteProtectedPaths WHERE ProtectionKey IN (SELECT value FROM json_each($keys))";
                    delPaths.Parameters.AddWithValueSafe("$keys", keyJson);
                    await delPaths.ExecuteNonQueryAsync(token);
                }
                await using var delProt = db.CreateCommand();
                delProt.Transaction = tx;
                delProt.CommandText = "DELETE FROM DeleteProtections WHERE ProtectionKey IN (SELECT value FROM json_each($keys))";
                delProt.Parameters.AddWithValueSafe("$keys", keyJson);
                await delProt.ExecuteNonQueryAsync(token);
            }
        }

        var existingMovies = new HashSet<long>();
        foreach (long[] movieChunk in candidates.Where(c => c.OriginalMovieId is > 0).Select(c => c.OriginalMovieId!.Value).Distinct().Chunk(500)) {
            await using var mq = db.CreateCommand();
            mq.Transaction = tx;
            mq.CommandText = "SELECT Id FROM Movies WHERE Id IN (SELECT value FROM json_each($ids))";
            mq.Parameters.AddWithValueSafe("$ids", JsonSerializer.Serialize(movieChunk));
            await using var mrows = await mq.ExecuteReaderAsync(token);
            while (await mrows.ReadAsync(token)) existingMovies.Add(mrows.GetInt64(0));
        }

        var referencedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string[] pathChunk in candidates.Where(c => !string.IsNullOrWhiteSpace(c.Path)).Select(c => c.Path!).Distinct(pathComparer).Chunk(400)) {
            foreach (string hit in await FindReferencedPathsAsync(db, tx, pathChunk, token))
                referencedPaths.Add(hit);
        }

        var cleanIds = new List<long>(candidates.Count);
        var deadRefAliases = new HashSet<string>(pathComparer);
        IReadOnlyList<string> managedRoots = targetClassification == "Missing"
            ? await ResolveManagedVisualRootsAsync(token)
            : [];
        int skippedProtected = 0;
        int skippedInUse = 0;
        foreach (var item in candidates) {
            bool isProtected = protectedIds.Contains(item.Id)
                || (item.Path is not null && protectedPathSet.Count > 0 && MediaMutationGuard.Aliases(item.Path).Any(protectedPathSet.Contains));
            if (isProtected) {
                skippedProtected++;
                continue;
            }
            if (targetClassification == "Missing") {
                bool existsOnDisk = item.Path is not null && SafeFileExists(item.Path);
                if (existsOnDisk) {
                    skippedInUse++;
                    continue;
                }
                cleanIds.Add(item.Id);
                if (item.Path is not null && (item.Path.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase) || IsPathInsideAnyManagedRoot(item.Path, managedRoots))) {
                    foreach (string alias in MediaMutationGuard.Aliases(item.Path))
                        deadRefAliases.Add(alias);
                }
                continue;
            }
            bool existsOnDiskForUnknown = item.Path is not null && SafeFileExists(item.Path);
            bool hasLiveMovie = item.OriginalMovieId is > 0 && existingMovies.Contains(item.OriginalMovieId.Value);
            bool hasLiveRef = item.Path is not null && referencedPaths.Contains(ReferenceKey(item.Path));
            if (existsOnDiskForUnknown && (hasLiveMovie || hasLiveRef)) {
                skippedInUse++;
                continue;
            }
            cleanIds.Add(item.Id);
        }
        int skipped = skippedProtected + skippedInUse;

        if (cleanIds.Count > 0) {
            string at = Now();
            foreach (long[] idChunk in cleanIds.Chunk(500)) {
                string idsJson = JsonSerializer.Serialize(idChunk);
                await using var upd = db.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE RetainedResources SET Classification='Deleted', MetadataJson=NULL, UpdatedAt=$at
                     WHERE Id IN (SELECT value FROM json_each($ids));
                    DELETE FROM OrphanResourceScanItems
                     WHERE ResourceId IN (SELECT value FROM json_each($ids));
                    """;
                upd.Parameters.AddWithValueSafe("$at", at);
                upd.Parameters.AddWithValueSafe("$ids", idsJson);
                await upd.ExecuteNonQueryAsync(token);
            }

            if (deadRefAliases.Count > 0) {
                bool hasMoviesTable = await HasTableAsync(db, "Movies", token, tx);
                bool hasNfoDocsTable = await HasTableAsync(db, "NfoDocuments", token, tx);
                bool hasImagesTable = await HasTableAsync(db, "Images", token, tx);
                bool hasCacheTable = await HasTableAsync(db, "ImageCacheEntries", token, tx);
                foreach (string[] aliasChunk in deadRefAliases.Chunk(400)) {
                    string pathsJson = JsonSerializer.Serialize(aliasChunk);
                    if (hasMoviesTable) {
                        await using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "UPDATE Movies SET NfoPath=NULL, UpdatedAt=$at WHERE NfoPath IN (SELECT value FROM json_each($paths))";
                        cmd.Parameters.AddWithValueSafe("$at", at);
                        cmd.Parameters.AddWithValueSafe("$paths", pathsJson);
                        await cmd.ExecuteNonQueryAsync(token);
                    }
                    if (hasNfoDocsTable) {
                        await using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM NfoDocuments WHERE FilePath IN (SELECT value FROM json_each($paths))";
                        cmd.Parameters.AddWithValueSafe("$paths", pathsJson);
                        await cmd.ExecuteNonQueryAsync(token);
                    }
                    if (hasCacheTable) {
                        await using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM ImageCacheEntries WHERE CachePath IN (SELECT value FROM json_each($paths)) OR SourceImagePath IN (SELECT value FROM json_each($paths))";
                        cmd.Parameters.AddWithValueSafe("$paths", pathsJson);
                        await cmd.ExecuteNonQueryAsync(token);
                    }
                    if (hasImagesTable) {
                        await using var cmd = db.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM Images WHERE FilePath IN (SELECT value FROM json_each($paths))";
                        cmd.Parameters.AddWithValueSafe("$paths", pathsJson);
                        await cmd.ExecuteNonQueryAsync(token);
                    }
                }
            }

            await using var reconcile = db.CreateCommand();
            reconcile.Transaction = tx;
            reconcile.CommandText = """
                UPDATE OrphanResourceScan SET
                    Total=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted'),
                    Confirmed=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Confirmed'),
                    Possible=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Possible'),
                    Unknown=(SELECT COUNT(*) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Unknown'),
                    EstimatedBytes=(SELECT COALESCE(SUM(s.Size),0) FROM OrphanResourceScanItems s JOIN RetainedResources r ON r.Id=s.ResourceId WHERE s.ScanTaskId=OrphanResourceScan.CompletedTaskId AND r.Classification<>'Deleted' AND s.Classification='Confirmed')
                WHERE Id=1;
                """;
            await reconcile.ExecuteNonQueryAsync(token);
        }

        await tx.CommitAsync(token);
        var skipParts = new List<string>(2);
        if (skippedProtected > 0) skipParts.Add($"受进行中任务保护 {skippedProtected} 条");
        if (skippedInUse > 0) skipParts.Add($"磁盘文件仍在用 {skippedInUse} 条");
        string msg = skipped == 0
            ? $"已清理 {cleanIds.Count} 条{label}（仅清理数据库失效登记，未触碰任何磁盘文件）。"
            : $"已清理 {cleanIds.Count} 条{label}，跳过 {skipped} 条（{string.Join("、", skipParts)}；未触碰任何磁盘文件）。";
        return new(cleanIds.Count, skipped, msg);
    }

    private async Task<bool> RunResourceTaskAsync(long taskId,CancellationToken token)
    {
        string json;
        await using(var db=await OpenAsync(SqliteOpenMode.ReadOnly,token)) json=(await ScalarTextAsync(db,"SELECT PayloadJson FROM Tasks WHERE Id=$id",token,("$id",taskId)))??"{}";
        using var document=JsonDocument.Parse(json);
        if(!document.RootElement.TryGetProperty("Mode",out var mode) || mode.GetString() is not ("orphan-scan" or "orphan-clean")) return false;
        try {
            if(mode.GetString()=="orphan-scan") await RunOrphanScanAsync(taskId,token);
            else await RunOrphanCleanupAsync(taskId,JsonSerializer.Deserialize<OrphanTaskPayload>(json)!,token);
        } catch(Exception error) {
            await using var db=await OpenAsync(SqliteOpenMode.ReadWrite);
            string? previous=await ScalarTextAsync(db,"SELECT Status FROM Tasks WHERE Id=$id",default,("$id",taskId));
            string status=error is OperationCanceledException?(previous=="Cancelled"?"Cancelled":"Pending"):"Failed";
            await ExecuteAsync(db,"UPDATE Tasks SET Status=$status,Stage=$status,ErrorMessage=$error,UpdatedAt=$at WHERE Id=$id",default,("$status",status),("$error",error.Message),("$at",Now()),("$id",taskId));
            if(mode.GetString()=="orphan-scan") await ExecuteAsync(db,"UPDATE OrphanResourceScan SET Status=$status,IsStale=1 WHERE Id=1",default,("$status",status));
        }
        return true;
    }
}
