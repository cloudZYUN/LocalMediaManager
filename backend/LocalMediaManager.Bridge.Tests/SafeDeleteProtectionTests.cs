using LocalMediaManager.Bridge;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed partial class SafeDeleteWorkflowTests
{
    [Fact]
    public async Task AcceptedTaskIsDurableButDoesNotClaimMovieHasBeenDeleted()
    {
        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        var state=await service.ReadDeleteStateAsync(task.TaskId);
        Assert.Equal("Pending",state.Status);Assert.Equal(new long[]{1},state.MovieIds);
        Assert.Equal(0,state.Success);Assert.Equal(1,state.Remaining);Assert.True(File.Exists(media));
        Assert.Contains(await service.ActiveDeleteStatesAsync(),s=>s.TaskId==task.TaskId);
        Assert.Equal(1,await ProductReader.ReadDeleteWallCountAsync(Database,new(),[],default));
        Assert.Equal(0,await ProductReader.ReadDeleteWallCountAsync(Database,new(),[1],default));
        await service.StartAsync(default);
        try {
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            state=await service.ReadDeleteStateAsync(task.TaskId);
            Assert.Equal(1,state.Success);Assert.Equal(0,state.Remaining);
            Assert.DoesNotContain(await service.ActiveDeleteStatesAsync(),s=>s.TaskId==task.TaskId);
            Assert.Equal(0,await ProductReader.ReadDeleteWallCountAsync(Database,new(),[],default));
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task UnresolvedOrganizerJournalStopsDeletionBeforeAnyVideoIsTouched()
    {
        await using(var db=await Open()) {
            await Execute(db,"INSERT INTO Tasks(Id,TaskType,Status,CreatedAt,UpdatedAt) VALUES(1,'Organizer','Failed','at','at'); INSERT INTO FileOperationJournal(TaskId,MovieId,MediaFileId,SourcePath,DestinationPath,OperationType,Status,SourceFingerprint,CreatedAt,UpdatedAt) VALUES(1,1,1,'source','destination','Move','RecoveryRequired','fingerprint','at','at')");
        }
        using var service=PermanentService(new TestPermanentFiles());
        var preview=await service.PreviewAsync(new([1],"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await service.StartAsync(default);
        try { Assert.Equal("Failed",await AwaitDelete(task.TaskId));Assert.True(File.Exists(media)); }
        finally { await service.StopAsync(default); }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(50)]
    public async Task BatchDeletionKeepsUnrelatedWritesAndPagingAvailable(int count)
    {
        var ids = new List<long> { 1 };
        await using(var db=await Open()) {
            await Execute(db,"PRAGMA journal_mode=WAL");
            for (int id=2;id<=count;id++) {
                string path=Path.Combine(root,$"fixture-{id}.mp4"); await File.WriteAllTextAsync(path,"test video");
                string poster=Path.Combine(root,$"poster-{id}.jpg"); await File.WriteAllTextAsync(poster,"test poster");
                await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES($id,$code,'Test',0,0,'pending','Test','at','at')",("$id",id),("$code",$"TEST-{id:000}"));
                await Execute(db,"INSERT INTO MediaFiles(MovieId,FilePath,NormalizedPath,FileName,Extension,FileSize,MediaType,SourceType,IsPrimary,ExistsState,CreatedAt,UpdatedAt) VALUES($id,$p,$p,'fixture.mp4','.mp4',10,'Video','Test',1,'Present','at','at')",("$id",id),("$p",path));
                await Execute(db,"INSERT INTO Images(MovieId,ImageType,FilePath,CreatedAt,UpdatedAt) VALUES($id,'Poster',$p,'at','at')",("$id",id),("$p",poster));
                ids.Add(id);
            }
            await Execute(db,"INSERT INTO Movies(Id,Code,Title,DurationSeconds,IsScraped,ScrapeStatus,LegacySource,CreatedAt,UpdatedAt) VALUES(1000,'KEEP','Unrelated',0,0,'pending','Test','at','at')");
        }
        using var service=PermanentService(new TestPermanentFiles { DelayMs=5 });
        var preview=await service.PreviewAsync(new(ids,"permanent"));
        var task=await service.ExecuteAsync(new SafeDeletePreviewCommand(ids,"permanent"),new(preview.ConfirmationToken,true,count,true));
        var timer=System.Diagnostics.Stopwatch.StartNew();
        await service.StartAsync(default);
        try {
            long longest=0;
            for(int i=0;i<10;i++) {
                await using var db=await Open();
                var wait=System.Diagnostics.Stopwatch.StartNew();
                await Execute(db,"UPDATE Movies SET UpdatedAt='unrelated write' WHERE Id=1000");
                Assert.True(await Scalar(db,"SELECT COUNT(*) FROM (SELECT Id FROM Movies ORDER BY Id LIMIT 10 OFFSET 0)")>0);
                longest=Math.Max(longest,wait.ElapsedMilliseconds);
                await Task.Delay(10);
            }
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            await using var verify=await Open();
            Assert.Equal(1,await Scalar(verify,"SELECT COUNT(*) FROM Movies"));
            Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM MediaFiles"));
            Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM Images"));
            Assert.Equal(0,await Scalar(verify,"SELECT COUNT(*) FROM DeleteProtections"));
            Assert.All(preview.Items.SelectMany(m=>m.Files).Where(f=>f.WillDelete),f=>Assert.False(File.Exists(f.Path)));
            var result=System.Text.Json.JsonSerializer.Deserialize<SafeDeleteTaskResult>((await Text(verify,"SELECT ResultJson FROM Tasks WHERE Id=$id",("$id",task.TaskId)))!)!;
            Assert.Equal(count,result.Success); Assert.Equal(0,result.Failed);
            Console.WriteLine($"Isolated batch {count}: actual completion={timer.ElapsedMilliseconds}ms, concurrent page/write max={longest}ms; ten checks, zero Error 5.");
        } finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task CancelAndRestartPreserveFenceAndOriginalTaskUntilSafeRetry()
    {
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first=PermanentService(new TestPermanentFiles { Entered=entered,Release=release });
        var preview=await first.PreviewAsync(new([1],"permanent"));
        var task=await first.ExecuteAsync(new SafeDeletePreviewCommand([1],"permanent"),new(preview.ConfirmationToken,true,1,true));
        await first.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await first.CancelAsync(task.TaskId);
        release.TrySetResult();
        await first.StopAsync(default);
        await using(var db=await Open()) {
            Assert.Equal(1,await Scalar(db,"SELECT COUNT(*) FROM DeleteProtections"));
            await Assert.ThrowsAsync<SqliteException>(()=>Execute(db,"DELETE FROM Tasks WHERE Id=$id",("$id",task.TaskId)));
        }
        // A new service instance has no in-memory history. Its durable fence is
        // already active before any worker or user resumes the original task.
        await Assert.ThrowsAnyAsync<IOException>(()=>MediaMutationGuard.EnterAsync(Database,1,[media],default));
        using var restarted=PermanentService(new TestPermanentFiles());
        await restarted.RetryAsync(task.TaskId);
        await restarted.StartAsync(default);
        try {
            Assert.Equal("Completed",await AwaitDelete(task.TaskId));
            await using var db=await Open();
            Assert.Equal(0,await Scalar(db,"SELECT COUNT(*) FROM Movies"));
            Assert.Equal(0,await Scalar(db,"SELECT COUNT(*) FROM DeleteProtections"));
        } finally { await restarted.StopAsync(default); }
    }

    [Fact]
    public async Task AdmissionCreatesMissingDataDirectoryOnFirstStartup()
    {
        string root = Path.Combine(Path.GetTempPath(), "lmm-admission-" + Guid.NewGuid().ToString("N"));
        string database = Path.Combine(root, "data", "LocalMediaManager.db");
        try
        {
            using var lease = await MediaMutationGuard.AdmissionAsync(database, true, default);
            Assert.True(File.Exists(database + ".delete-admission"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AdmissionDrainsExistingFileWriterBeforeFenceWithoutTakingSqliteLock()
    {
        using var writing=await MediaMutationGuard.EnterAsync(Database,1,[media],default);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<IDisposable> install=MediaMutationGuard.AdmissionAsync(Database,true,timeout.Token);
        await Task.Delay(50);
        Assert.False(install.IsCompleted);
        await using(var db=await Open()) await Execute(db,"UPDATE Movies SET UpdatedAt=UpdatedAt WHERE Id=1");
        writing.Dispose();
        using var acquired=await install;
    }
}
