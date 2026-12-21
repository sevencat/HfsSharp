using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace HfsSharp.Foundation;

/// <summary>List protocol operation names shared with the HFS frontend (cross.ts LIST).</summary>
public static class ListOps
{
    public const string Add = "+";
    public const string Remove = "-";
    public const string Update = "=";
    public const string Props = "props";
    public const string Ready = "ready";
    public const string Error = "e";
}

public sealed class SendListOptions<T>
{
    public TimeSpan BufferTime { get; init; } = TimeSpan.FromMilliseconds(200);
    public IEnumerable<T>? AddAtStart { get; init; }
    public Action<SendList<T>>? DoAtStart { get; init; }
    public Action<SendList<T>>? OnEnd { get; init; }
    public JsonTypeInfo<T>? EntryTypeInfo { get; init; }
    public Func<T, JsonNode?>? Serializer { get; init; }
}

public sealed record CollectInitialResult(JsonObject Props, JsonArray List, JsonNode? Error);

/// <summary>
/// Dynamic list channel mirroring HFS's SendListReadable: batches list operations
/// (add/remove/update/props/ready/error/custom) and exposes them for the SSE
/// writer or for one-shot JSON collection (<see cref="CollectInitialAsync"/>).
/// </summary>
public sealed class SendList<T> : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly List<JsonArray> _buffer = [];
    private readonly Channel<JsonArray> _channel = Channel.CreateUnbounded<JsonArray>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly TimeSpan _bufferTime;
    private readonly Action<SendList<T>>? _onEnd;
    private Timer? _timer;
    private bool _closed;
    private bool _endNotified;
    private JsonNode? _lastError;

    public SendList(SendListOptions<T>? options = null)
    {
        options ??= new SendListOptions<T>();
        _bufferTime = options.BufferTime < TimeSpan.Zero ? TimeSpan.Zero : options.BufferTime;
        _onEnd = options.OnEnd;
        Serializer = options.Serializer ?? BuildSerializer(options.EntryTypeInfo);

        if (options.AddAtStart is not null)
        {
            foreach (var entry in options.AddAtStart)
                Add(entry);
            Ready();
        }
        if (options.DoAtStart is not null)
            _ = Task.Run(() => options.DoAtStart(this));
    }

    private Func<T, JsonNode?> Serializer { get; }

    private static Func<T, JsonNode?> BuildSerializer(JsonTypeInfo<T>? typeInfo)
    {
        if (typeInfo is not null)
            return value => value is null ? null : JsonSerializer.SerializeToNode(value, typeInfo);
        return value => value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            string s => JsonValue.Create(s),
            bool b => JsonValue.Create(b),
            int i => JsonValue.Create(i),
            long l => JsonValue.Create(l),
            double d => JsonValue.Create(d),
            decimal m => JsonValue.Create(m),
            _ => throw new InvalidOperationException("SendList requires EntryTypeInfo or Serializer for this entry type."),
        };
    }

    public JsonNode? LastError => _lastError;

    public bool IsClosed
    {
        get
        {
            lock (_sync)
                return _closed;
        }
    }

    public void Add(T rec)
    {
        Enqueue(new JsonArray(JsonValue.Create(ListOps.Add), SerializeEntry(rec)));
    }

    public void Remove(JsonNode? search)
    {
        Enqueue(new JsonArray(JsonValue.Create(ListOps.Remove), search?.DeepClone()));
    }

    public void Update(JsonNode? search, JsonNode? change)
    {
        if (change is JsonObject obj && obj.Count == 0)
            return;
        Enqueue(new JsonArray(JsonValue.Create(ListOps.Update), search?.DeepClone(), change?.DeepClone()));
    }

    public void Ready()
    {
        Enqueue(new JsonArray(JsonValue.Create(ListOps.Ready)));
    }

    public void Props(JsonNode? props)
    {
        Enqueue(new JsonArray(JsonValue.Create(ListOps.Props), props?.DeepClone()));
    }

    public void Custom(string name, JsonNode? data = null)
    {
        var record = new JsonArray(JsonValue.Create(name));
        if (data is not null)
            record.Add((JsonNode?)data.DeepClone());
        Enqueue(record);
    }

    public void Error(JsonNode? message, bool close = false, JsonNode? props = null)
    {
        var record = new JsonArray(JsonValue.Create(ListOps.Error), (JsonNode?)message?.DeepClone());
        if (props is not null)
            record.Add((JsonNode?)props.DeepClone());
        _lastError = message;
        Enqueue(record);
        if (close)
            Close();
    }

    public void Close()
    {
        lock (_sync)
        {
            if (_closed)
                return;
            FlushLocked();
            _closed = true;
            _timer?.Dispose();
            _timer = null;
            _channel.Writer.TryComplete();
        }
        NotifyEnd();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await ValueTask.CompletedTask;
    }

    private JsonNode? SerializeEntry(T rec) => Serializer(rec);

    private void Enqueue(JsonArray record)
    {
        lock (_sync)
        {
            if (_closed)
                return;
            _buffer.Add(record);
            if (_buffer.Count > 10_000)
            {
                FlushLocked();
                return;
            }
            if (_timer is null)
            {
                _timer = new Timer(static state =>
                {
                    if (state is SendList<T> list)
                        list.OnTimer();
                }, this, _bufferTime, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnTimer()
    {
        lock (_sync)
        {
            _timer = null;
            FlushLocked();
        }
    }

    private void FlushLocked()
    {
        if (_buffer.Count == 0)
            return;
        var batch = new JsonArray();
        foreach (var record in _buffer)
            batch.Add((JsonNode)record);
        _buffer.Clear();
        _channel.Writer.TryWrite(batch);
    }

    private void NotifyEnd()
    {
        if (_endNotified)
            return;
        _endNotified = true;
        try { _onEnd?.Invoke(this); }
        catch (Exception ex) { Console.Error.WriteLine("SendList onEnd failed: " + ex.Message); }
    }

    /// <summary>Reads batches of list records until the list is closed.</summary>
    public async IAsyncEnumerable<JsonArray> ReadBatchesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out var batch))
                yield return batch;
        }
    }

    /// <summary>
    /// Replays queued operations until the "ready" marker and returns a snapshot,
    /// matching SendListReadable.collectInitial().
    /// </summary>
    public async Task<CollectInitialResult> CollectInitialAsync(CancellationToken cancellationToken = default)
    {
        var props = new JsonObject();
        var list = new JsonArray();
        JsonNode? error = null;

        while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_channel.Reader.TryRead(out var batch))
            {
                foreach (var item in batch)
                {
                    if (item is not JsonArray record || record.Count == 0)
                        continue;
                    var op = record[0]?.GetValue<string>();
                    switch (op)
                    {
                        case ListOps.Add:
                            if (record.Count > 1 && record[1] is not null)
                                list.Add((JsonNode?)record[1]!.DeepClone());
                            break;
                        case ListOps.Remove:
                            if (record.Count > 1 && record[1] is JsonObject search)
                            {
                                for (var i = list.Count - 1; i >= 0; i--)
                                {
                                    if (Matches(list[i], search))
                                    {
                                        list.RemoveAt(i);
                                        break;
                                    }
                                }
                            }
                            break;
                        case ListOps.Update:
                            if (record.Count > 2 && record[1] is JsonObject updateSearch && record[2] is JsonObject change)
                            {
                                foreach (var entry in list)
                                {
                                    if (Matches(entry, updateSearch) && entry is JsonObject target)
                                    {
                                        foreach (var kv in change)
                                        {
                                            if (kv.Value is null)
                                                target.Remove(kv.Key);
                                            else
                                                target[kv.Key] = kv.Value?.DeepClone();
                                        }
                                        break;
                                    }
                                }
                            }
                            break;
                        case ListOps.Props:
                            if (record.Count > 1 && record[1] is JsonObject p)
                            {
                                foreach (var kv in p)
                                    props[kv.Key] = kv.Value?.DeepClone();
                            }
                            break;
                        case ListOps.Error:
                            error = record.Count > 1 ? record[1]?.DeepClone() : null;
                            break;
                        case ListOps.Ready:
                            return new CollectInitialResult(props, list, error);
                    }
                }
            }
        }
        return new CollectInitialResult(props, list, error);
    }

    private static bool Matches(JsonNode? candidate, JsonObject search)
    {
        if (candidate is not JsonObject obj)
            return false;
        foreach (var kv in search)
        {
            if (!obj.TryGetPropertyValue(kv.Key, out var value) || !JsonNode.DeepEquals(value, kv.Value))
                return false;
        }
        return true;
    }
}
