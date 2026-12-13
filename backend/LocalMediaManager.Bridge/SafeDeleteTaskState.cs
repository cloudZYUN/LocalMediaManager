using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalMediaManager.Bridge;

public sealed record DeleteWallCountCommand(FilteredMovieSyncCommand Filters,IReadOnlyList<long> ExcludedMovieIds);
public sealed record DeleteMovieState(long MovieId,string Status,string Message);
public sealed record DeleteTaskState(long TaskId,string Status,IReadOnlyList<long> MovieIds,int Success,int Failed,int Remaining,IReadOnlyList<DeleteMovieState> Items);

public sealed partial class SafeDeleteWorkflowService
{
    public async Task<DeleteTaskState> ReadDeleteStateAsync(long taskId, CancellationToken token = default)
    {
        await using var db = await OpenAsync(SqliteOpenMode.ReadOnly,token);
        await using var read=db.CreateCommand();
        read.CommandText="SELECT Status,PayloadJson,ResultJson FROM Tasks WHERE Id=$id AND TaskType IN ('DeleteMedia','DeleteMetadata')";
        read.Parameters.AddWithValueSafe("$id",taskId);
        await using var row=await read.ExecuteReaderAsync(token);
        if(!await row.ReadAsync(token)) throw new KeyNotFoundException("删除任务记录不存在。");
        var payload=JsonSerializer.Deserialize<SafeDeleteTaskPayload>(row.GetString(1))!;
        var result=row.IsDBNull(2)?null:JsonSerializer.Deserialize<SafeDeleteTaskResult>(row.GetString(2));
        var items=result?.Items.Select(i=>new DeleteMovieState(i.MovieId,i.Status,i.Message)).ToArray()??[];
        int success=items.Count(i=>i.Status=="Success"),failed=items.Count(i=>i.Status is not ("Success" or "InProgress"));
        return new(taskId,row.GetString(0),payload.MovieIds,success,failed,Math.Max(0,payload.MovieIds.Count-success-failed),items);
    }

    public async Task<IReadOnlyList<DeleteTaskState>> ActiveDeleteStatesAsync(CancellationToken token = default)
    {
        var result = new List<DeleteTaskState>();
        await using var db = await OpenAsync(SqliteOpenMode.ReadOnly, token);
        await using var read = db.CreateCommand();
        read.CommandText = "SELECT Id,Status,PayloadJson,ResultJson FROM Tasks WHERE TaskType IN ('DeleteMedia','DeleteMetadata') AND Status IN ('Pending','Running','Paused') ORDER BY Id";
        await using var rows = await read.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token)) {
            long id = rows.GetInt64(0);
            var payload = JsonSerializer.Deserialize<SafeDeleteTaskPayload>(rows.GetString(2));
            if (payload is null || payload.PreserveMovies) continue;
            var taskResult = rows.IsDBNull(3) ? null : JsonSerializer.Deserialize<SafeDeleteTaskResult>(rows.GetString(3));
            var items = taskResult?.Items.Select(i => new DeleteMovieState(i.MovieId, i.Status, i.Message)).ToArray() ?? [];
            int success = items.Count(i => i.Status == "Success"), failed = items.Count(i => i.Status is not ("Success" or "InProgress"));
            result.Add(new(id, rows.GetString(1), payload.MovieIds, success, failed, Math.Max(0, payload.MovieIds.Count - success - failed), items));
        }
        return result;
    }
}
