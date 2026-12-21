using System.Diagnostics;

namespace HfsSharp.Foundation;

/// <summary>
/// Token bucket used for bandwidth throttling. Tokens are bytes; the bucket holds
/// one second worth of tokens and is refilled continuously.
/// </summary>
public sealed class TokenBucket
{
    private readonly object _sync = new();
    private double _bucketSize;
    private double _tokens;
    private double _bytesPerSecond;
    private long _lastRefillTicks;

    public TokenBucket(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || bytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond), "invalid bytesPerSecond");
        _bytesPerSecond = bytesPerSecond;
        _bucketSize = bytesPerSecond;
        _tokens = bytesPerSecond;
        _lastRefillTicks = Stopwatch.GetTimestamp();
    }

    public double BytesPerSecond
    {
        get
        {
            lock (_sync)
                return _bytesPerSecond;
        }
    }

    public double BucketSize
    {
        get
        {
            lock (_sync)
                return _bucketSize;
        }
    }

    public void UpdateRate(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || bytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond), "invalid bytesPerSecond");
        lock (_sync)
        {
            Refill();
            _bytesPerSecond = bytesPerSecond;
            _bucketSize = bytesPerSecond;
            _tokens = Math.Min(_tokens, bytesPerSecond);
        }
    }

    private void Refill()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _lastRefillTicks) / (double)Stopwatch.Frequency;
        _lastRefillTicks = now;
        if (double.IsPositiveInfinity(_bytesPerSecond))
        {
            _tokens = double.PositiveInfinity;
            return;
        }
        _tokens = Math.Min(_bucketSize, _tokens + elapsed * _bytesPerSecond);
    }

    /// <summary>Waits until <paramref name="count"/> tokens are available, then consumes them.</summary>
    public async ValueTask RemoveTokensAsync(double count, CancellationToken cancellationToken = default)
    {
        if (count <= 0)
            return;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double waitSeconds;
            lock (_sync)
            {
                if (double.IsPositiveInfinity(_bytesPerSecond))
                    return;
                Refill();
                if (_tokens >= count)
                {
                    _tokens -= count;
                    return;
                }
                if (count > _bucketSize)
                    throw new InvalidOperationException($"Requested {count} tokens, more than bucket size {_bucketSize}.");
                waitSeconds = (_bucketSize > 0 ? (count - _tokens) / _bytesPerSecond : 0);
            }

            var delayMs = (int)Math.Ceiling(waitSeconds * 1000);
            if (delayMs < 1)
                delayMs = 1;
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// A throttle limit that can be shared by many streams, optionally chained to a
/// parent group (e.g. per-IP limit inside a global limit), mirroring ThrottleGroup.
/// </summary>
public sealed class ThrottleGroup
{
    private readonly object _sync = new();
    private double _limitKbps;
    private TokenBucket _bucket;

    public ThrottleGroup(double limitKbps, ThrottleGroup? parent = null)
    {
        if (double.IsNaN(limitKbps) || limitKbps < 0)
            throw new ArgumentOutOfRangeException(nameof(limitKbps), "invalid bytesPerSecond");
        Parent = parent;
        _limitKbps = limitKbps;
        _bucket = new TokenBucket(ToBytesPerSecond(limitKbps));
    }

    public ThrottleGroup? Parent { get; }

    public double LimitKbps
    {
        get
        {
            lock (_sync)
                return _limitKbps;
        }
    }

    public double LimitBytesPerSecond
    {
        get
        {
            lock (_sync)
                return _bucket.BytesPerSecond;
        }
    }

    public double BucketSize
    {
        get
        {
            lock (_sync)
                return _bucket.BucketSize;
        }
    }

    public void UpdateLimit(double limitKbps)
    {
        if (double.IsNaN(limitKbps) || limitKbps < 0)
            throw new ArgumentOutOfRangeException(nameof(limitKbps), "invalid bytesPerSecond");
        lock (_sync)
        {
            _limitKbps = limitKbps;
            _bucket.UpdateRate(ToBytesPerSecond(limitKbps));
        }
    }

    /// <summary>Largest chunk that keeps pacing responsive within the smallest bucket.</summary>
    public long SuggestChunkSize()
    {
        var min = double.PositiveInfinity;
        for (var group = this; group is not null; group = group.Parent)
        {
            var size = group.BucketSize;
            if (size < min)
                min = size;
        }
        if (double.IsPositiveInfinity(min))
            return 1024 * 1024;
        return Math.Max(1, (long)(min / 10));
    }

    public async ValueTask ConsumeAsync(long bytes, CancellationToken cancellationToken = default)
    {
        if (bytes <= 0 || double.IsPositiveInfinity(LimitBytesPerSecond))
            return;
        if (Parent is not null)
            await Parent.ConsumeAsync(bytes, cancellationToken).ConfigureAwait(false);
        await _bucket.RemoveTokensAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private static double ToBytesPerSecond(double kbps) =>
        double.IsPositiveInfinity(kbps) ? kbps : kbps * 1000;
}

/// <summary>
/// Read-through stream that paces data according to a <see cref="ThrottleGroup"/>
/// and reports transfer statistics (used for download throttling and connection speed).
/// </summary>
public sealed class ThrottledStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly object _sync = new();
    private long _sent;
    private long _totalSent;
    private long _lastSpeedTicks;
    private double _lastSpeed;

    public ThrottledStream(Stream inner, ThrottleGroup group, ThrottledStream? copyStats = null, bool leaveOpen = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        Group = group ?? throw new ArgumentNullException(nameof(group));
        _leaveOpen = leaveOpen;
        if (copyStats is not null)
        {
            lock (copyStats._sync)
            {
                _sent = copyStats._sent;
                _totalSent = copyStats._totalSent;
                _lastSpeedTicks = copyStats._lastSpeedTicks;
                _lastSpeed = copyStats._lastSpeed;
            }
        }
        _lastSpeedTicks = Stopwatch.GetTimestamp();
    }

    public ThrottleGroup Group { get; }

    public event Action<long>? Sent;

    public long TotalSent
    {
        get
        {
            lock (_sync)
                return _totalSent;
        }
    }

    /// <summary>Speed in KB/s (bytes per millisecond), recalculated at most once per second.</summary>
    public double GetSpeedKbPerSec()
    {
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _lastSpeedTicks) / (double)Stopwatch.Frequency;
            if (elapsed >= 1.0)
            {
                _lastSpeed = _sent / (elapsed * 1000.0);
                _sent = 0;
                _lastSpeedTicks = now;
            }
            return _lastSpeed;
        }
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
            return 0;
        var chunk = (int)Math.Min(buffer.Length, Math.Max(1, Group.SuggestChunkSize()));
        var read = await _inner.ReadAsync(buffer[..chunk], cancellationToken).ConfigureAwait(false);
        if (read <= 0)
            return 0;

        await Group.ConsumeAsync(read, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            _sent += read;
            _totalSent += read;
        }
        Sent?.Invoke(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Group.ConsumeAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            _sent += buffer.Length;
            _totalSent += buffer.Length;
        }
        Sent?.Invoke(buffer.Length);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
            _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_leaveOpen)
            await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

}

/// <summary>Counts concurrent holders per key and rejects acquisitions above a limit.</summary>
public sealed class KeyedConcurrencyLimiter<TKey> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, int> _counts = new();

    /// <summary>Returns a lease on success, or null when the limit is already reached.</summary>
    public IDisposable? Acquire(TKey key, int max)
    {
        lock (_sync)
        {
            var current = _counts.GetValueOrDefault(key);
            if (max > 0 && current >= max)
                return null;
            _counts[key] = current + 1;
            return new Lease(this, key);
        }
    }

    public int Count(TKey key)
    {
        lock (_sync)
            return _counts.GetValueOrDefault(key);
    }

    private void Release(TKey key)
    {
        lock (_sync)
        {
            if (!_counts.TryGetValue(key, out var current))
                return;
            if (current <= 1)
                _counts.Remove(key);
            else
                _counts[key] = current - 1;
        }
    }

    private sealed class Lease(KeyedConcurrencyLimiter<TKey> owner, TKey key) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(key);
        }
    }
}

/// <summary>Wraps a stream and cuts it off after a maximum number of bytes (createStreamLimiter).</summary>
public sealed class LimitedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _limit;
    private long _read;

    public LimitedReadStream(Stream inner, long limit)
    {
        _inner = inner;
        _limit = Math.Max(0, limit);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _limit;
    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var left = _limit - _read;
        if (left <= 0 || buffer.Length == 0)
            return ValueTask.FromResult(0);
        var wanted = (int)Math.Min(buffer.Length, left);
        var read = _inner.ReadAsync(buffer[..wanted], cancellationToken);
        if (read.IsCompletedSuccessfully)
        {
            var n = read.Result;
            _read += n;
            return ValueTask.FromResult(n);
        }
        return Await(read, wanted, cancellationToken);
    }

    private async ValueTask<int> Await(ValueTask<int> pending, int wanted, CancellationToken ct)
    {
        var n = await pending.ConfigureAwait(false);
        _read += n;
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}
