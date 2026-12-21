using System.Diagnostics;
using System.Text.Json;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Storage;
using HfsSharp.Vfs;
using Xunit;

namespace HfsSharp.Tests;

public class SlowFileStatTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public async Task RunAsync_Returns_Result()
    {
        var value = await SlowFileStat.RunAsync<string>(() => "ok", 1, CancellationToken.None);
        Assert.Equal("ok", value);
    }

    [Fact]
    public async Task RunAsync_Times_Out_Without_Hanging()
    {
        using var gate = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = SlowFileStat.RunAsync<string>(() =>
        {
            started.TrySetResult();
            gate.Wait();
            return "late";
        }, 1, CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var timer = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() => task);
            timer.Stop();
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3));
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task RunAsync_Honors_Cancellation()
    {
        using var gate = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = SlowFileStat.RunAsync<string>(() =>
        {
            started.TrySetResult();
            gate.Wait();
            return "late";
        }, 30, cts.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task ProbeAsync_Reads_Local_File()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-slow-stat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "probe.txt");
        File.WriteAllText(path, "12345");
        try
        {
            var info = await SlowFileStat.ProbeAsync(path, 1, CancellationToken.None);
            Assert.IsType<FileInfo>(info);
            Assert.Equal(5, ((FileInfo)info!).Length);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Smart_Unc_Folder_Detection_Treats_Share_As_Folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-smart-unc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var store = new HfsStore(Path.Combine(dir, "ui.blite"));
        try
        {
            var accounts = new AccountService(new HfsConfigService(store), new EventBus());
            var vfs = "{\"source\":" + JsonSerializer.Serialize(@"\\server\share") + "}";
            var tree = new VfsTree(Json(vfs), accounts, new HfsConfig { SmartUncFolderDetection = true });
            var root = tree.UrlToNode("/");
            Assert.NotNull(root);
            Assert.True(tree.NodeIsFolder(root!));

            Assert.True(VfsTree.IsSmartUncFolderCandidate(@"\\server\share"));
            Assert.False(VfsTree.IsSmartUncFolderCandidate(@"\\server\share.txt"));
            Assert.False(VfsTree.IsSmartUncFolderCandidate(@"C:\temp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
