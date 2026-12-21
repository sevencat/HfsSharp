namespace HfsSharp.Foundation;

/// <summary>
/// Timeout/cancellation wrapper for blocking filesystem probes (UNC shares and slow disks).
/// The blocking work itself cannot always be interrupted, but the caller never stays blocked.
/// </summary>
public static class SlowFileStat
{
    public static async Task<T?> RunAsync<T>(
        Func<T?> operation, int timeoutSeconds, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(operation);

        var work = Task.Run(operation, CancellationToken.None);
        _ = work.ContinueWith(
            static task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        var delay = Task.Delay(Timeout.Infinite, timeout.Token);
        _ = delay.ContinueWith(
            static task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var completed = await Task.WhenAny(work, delay).ConfigureAwait(false);
        if (completed != work)
        {
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
            throw new TimeoutException();
        }
        return await work.ConfigureAwait(false);
    }

    public static Task<FileSystemInfo?> ProbeAsync(
        string path, int timeoutSeconds, CancellationToken ct) =>
        RunAsync<FileSystemInfo>(() =>
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            info.Refresh();
            return info.Exists ? info : null;
        }, timeoutSeconds, ct);

    public static Task<FileInfo?> ProbeFileAsync(
        string path, int timeoutSeconds, CancellationToken ct) =>
        RunAsync<FileInfo>(() =>
        {
            var info = new FileInfo(path);
            info.Refresh();
            return info.Exists ? info : null;
        }, timeoutSeconds, ct);
}
