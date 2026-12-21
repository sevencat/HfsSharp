namespace HfsSharp.Foundation;

public sealed class DebounceOptions
{
    /// <summary>Time to wait after invocation; renewed on each call.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.Zero;
    /// <summary>Optional upper bound for continuously renewed waits.</summary>
    public TimeSpan MaxWait { get; init; } = Timeout.InfiniteTimeSpan;
    public bool Leading { get; init; }
    /// <summary>Cache the last successful result for this duration.</summary>
    public TimeSpan Retain { get; init; } = TimeSpan.Zero;
    /// <summary>Cache the last failed result for this duration (defaults to <see cref="Retain"/>).</summary>
    public TimeSpan? RetainFailure { get; init; }
    /// <summary>Return the running invocation instead of queuing. Auto-enabled by Retain/RetainFailure.</summary>
    public bool? ReuseRunning { get; init; }
    public bool Cancelable { get; init; }
}

/// <summary>
/// C# counterpart of HFS's debounceAsync: coalesces bursts of calls, keeps a single
/// async invocation from overlapping another, and optionally retains results.
/// </summary>
public sealed class AsyncDebouncer<T>
{
    private readonly object _sync = new();
    private readonly Func<Task<T>> _callback;
    private readonly TimeSpan _wait;
    private readonly TimeSpan _maxWait;
    private readonly bool _leading;
    private readonly TimeSpan _retain;
    private readonly TimeSpan _retainFailure;
    private readonly bool _reuseRunning;
    private readonly bool _cancelable;

    private long _startedAt;          // tick ms of latest execution start
    private long _latestTimestamp;    // tick ms of latest execution completion
    private Task<T>? _runningTask;
    private Task<T>? _latestTask;
    private bool _latestHasFailed;
    private long _waitingSince;       // 0 = nobody waiting
    private long _pendingSeq;         // 0 = nobody waiting
    private long _seq;
    private TaskCompletionSource<T>? _latestTcs;
    private CancellationTokenSource? _delayCts;

    public AsyncDebouncer(Func<Task<T>> callback, DebounceOptions? options = null)
    {
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        options ??= new DebounceOptions();
        _wait = options.Wait;
        _maxWait = options.MaxWait;
        _leading = options.Leading;
        _retain = options.Retain;
        _retainFailure = options.RetainFailure ?? options.Retain;
        _reuseRunning = options.ReuseRunning ?? (options.Retain > TimeSpan.Zero || options.RetainFailure is { } rf && rf > TimeSpan.Zero);
        _cancelable = options.Cancelable;
    }

    public bool IsWorking
    {
        get
        {
            lock (_sync)
                return _runningTask is not null;
        }
    }

    public void ClearRetain()
    {
        lock (_sync)
        {
            _latestTask = null;
            _latestTimestamp = 0;
        }
    }

    public Task<T> InvokeAsync()
    {
        Task<T>? retained;
        TaskCompletionSource<T> mine;
        long seq;
        var delayMs = 0;

        lock (_sync)
        {
            if (_reuseRunning && _runningTask is not null)
                return _runningTask;

            var now = Environment.TickCount64;
            if (_latestTask is not null && now - _latestTimestamp < RetainMs())
            {
                retained = _latestTask;
                mine = null!;
                seq = 0;
            }
            else
            {
                retained = null;
                seq = ++_seq;
                _pendingSeq = seq;
                if (_waitingSince == 0)
                    _waitingSince = now;
                mine = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                _latestTcs = mine;

                var waitingCap = _maxWait == Timeout.InfiniteTimeSpan
                    ? double.PositiveInfinity
                    : _maxWait.TotalMilliseconds - (now - _waitingSince);
                var waitFor = _leading && _startedAt > 0
                    ? _wait.TotalMilliseconds - (now - _startedAt)
                    : _wait.TotalMilliseconds;
                delayMs = (int)Math.Max(0, Math.Min(int.MaxValue, Math.Min(waitingCap, Math.Max(0, waitFor))));
            }
        }

        if (retained is not null)
            return retained;
        return RunInvocationAsync(seq, mine, delayMs);
    }

    private long RetainMs()
    {
        var duration = _latestHasFailed ? _retainFailure : _retain;
        return (long)duration.TotalMilliseconds;
    }

    private async Task<T> RunInvocationAsync(long seq, TaskCompletionSource<T> mine, int delayMs)
    {
        if (delayMs > 0)
        {
            CancellationToken token;
            lock (_sync)
            {
                _delayCts?.Dispose();
                _delayCts = new CancellationTokenSource();
                token = _delayCts.Token;
            }
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registered = token.Register(() => signal.TrySetResult(true));
            try
            {
                await Task.WhenAny(Task.Delay(delayMs), signal.Task).ConfigureAwait(false);
            }
            finally
            {
                registered.Dispose();
            }
        }

        while (true)
        {
            Task<T>? forward = null;
            Task<T>? waitRunning = null;
            Task<T>? start = null;
            lock (_sync)
            {
                if (_pendingSeq != seq)
                {
                    forward = _latestTcs?.Task;
                }
                else if (_runningTask is not null)
                {
                    waitRunning = _runningTask;
                }
                else
                {
                    _pendingSeq = 0;
                    _waitingSince = 0;
                    _delayCts?.Dispose();
                    _delayCts = null;
                    _startedAt = Environment.TickCount64;
                    try
                    {
                        start = _callback();
                    }
                    catch (Exception ex)
                    {
                        start = Task.FromException<T>(ex);
                    }
                    _runningTask = start;
                }
            }

            if (forward is not null)
            {
                var forwarded = await forward.ConfigureAwait(false);
                mine.TrySetResult(forwarded);
                return forwarded;
            }
            if (start is not null)
                return await FinishAsync(start, mine).ConfigureAwait(false);

            // Wait for the currently running invocation to finish, then re-check whether
            // a fresher call replaced ours while waiting (non-overlapping invocations).
            try { await waitRunning!.ConfigureAwait(false); } catch { }
        }
    }

    private async Task<T> FinishAsync(Task<T> running, TaskCompletionSource<T> mine)
    {
        try
        {
            var result = await running.ConfigureAwait(false);
            lock (_sync)
            {
                _latestTask = running;
                _latestHasFailed = false;
                _latestTimestamp = Environment.TickCount64;
                _runningTask = null;
            }
            mine.TrySetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _latestTask = running;
                _latestHasFailed = true;
                _latestTimestamp = Environment.TickCount64;
                _runningTask = null;
            }
            mine.TrySetException(ex);
            throw;
        }
    }

    public Task<T> FlushAsync()
    {
        TaskCompletionSource<T>? tc;
        long seq;
        lock (_sync)
        {
            if (_runningTask is not null)
                return _runningTask;
            seq = _pendingSeq;
            tc = _latestTcs;
            _delayCts?.Cancel();
        }
        if (seq == 0 || tc is null)
            return Task.FromResult<T>(default!);
        return tc.Task;
    }

    public void Cancel()
    {
        if (!_cancelable)
            return;
        TaskCompletionSource<T>? tc;
        lock (_sync)
        {
            _pendingSeq = 0;
            _waitingSince = 0;
            tc = _latestTcs;
            _delayCts?.Cancel();
        }
        tc?.TrySetResult(default!);
    }
}
