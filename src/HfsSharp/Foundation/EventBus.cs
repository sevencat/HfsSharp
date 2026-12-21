namespace HfsSharp.Foundation;

public sealed class OnOptions
{
    public int WarnAfter { get; init; } = 10;
    public bool CallNow { get; init; }
}

public sealed class EventEmitContext
{
    public required string Event { get; init; }
    public List<object?> Output { get; } = [];
    public bool IsDefaultPrevented { get; private set; }

    public void PreventDefault() => IsDefaultPrevented = true;
}

public delegate object? HfsEventHandler(object? args, EventEmitContext context);

public sealed class EventEmitResult
{
    public required List<object?> Output { get; init; }
    public bool IsDefaultPrevented { get; init; }
}

/// <summary>
/// Managed equivalent of HFS's BetterEventEmitter: named events with unsubscribe
/// tokens, listener-count warnings, once-listeners, cancellable emits and async emits.
/// </summary>
public sealed class EventBus
{
    private readonly object _sync = new();
    private readonly Dictionary<string, List<HfsEventHandler>> _listeners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<int>>> _listenerWatchers = new(StringComparer.Ordinal);

    /// <summary>Sentinel a listener may return to mark the event as default-prevented.</summary>
    public object Stop { get; } = new();

    public Action On(string eventName, HfsEventHandler handler, OnOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);
        options ??= new OnOptions();

        lock (_sync)
        {
            if (!_listeners.TryGetValue(eventName, out var list))
            {
                list = [];
                _listeners[eventName] = list;
            }
            list.Add(handler);
            if (list.Count > options.WarnAfter)
                Console.Error.WriteLine($"Warning: many event listeners for {eventName} ({list.Count})");
        }
        NotifyListenersChanged(eventName);

        if (options.CallNow)
            _ = Task.Run(() => handler(null, new EventEmitContext { Event = eventName }));

        return () => Remove(eventName, handler);
    }

    public Action On<T>(string eventName, Action<T> handler, OnOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        HfsEventHandler wrapper = (args, _) =>
        {
            if (args is T typed)
                handler(typed);
            return null;
        };
        return On(eventName, wrapper, options);
    }

    public Action On<T>(IEnumerable<string> eventNames, Action<T> handler, OnOptions? options = null)
    {
        var subs = eventNames.Select(name => On(name, handler, options)).ToList();
        return () =>
        {
            foreach (var sub in subs)
                sub();
        };
    }

    /// <summary>Invoked with the new listener count whenever listeners of an event change.</summary>
    public Action Subscribe<T>(string eventName, Action<T> handler) => On(eventName, handler);

    public Action OnListeners(string eventName, Action<int> watcher)
    {
        lock (_sync)
        {
            if (!_listenerWatchers.TryGetValue(eventName, out var list))
            {
                list = [];
                _listenerWatchers[eventName] = list;
            }
            list.Add(watcher);
        }
        return () =>
        {
            lock (_sync)
            {
                if (_listenerWatchers.TryGetValue(eventName, out var list))
                    list.Remove(watcher);
            }
        };
    }

    public EventEmitResult Emit(string eventName, object? args = null)
    {
        List<HfsEventHandler>? snapshot;
        lock (_sync)
            snapshot = _listeners.TryGetValue(eventName, out var list) && list.Count > 0 ? [.. list] : null;

        if (snapshot is null)
            return new EventEmitResult { Output = [], IsDefaultPrevented = false };

        var context = new EventEmitContext { Event = eventName };
        foreach (var handler in snapshot)
        {
            object? result;
            try
            {
                result = handler(args, context);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Event listener failed for '{eventName}': {ex.Message}");
                continue;
            }
            if (ReferenceEquals(result, Stop))
                context.PreventDefault();
            else if (result is not null)
                context.Output.Add(result);
        }
        return new EventEmitResult { Output = context.Output, IsDefaultPrevented = context.IsDefaultPrevented };
    }

    public List<object?> Emit(string eventName, object? args, out bool isDefaultPrevented)
    {
        var result = Emit(eventName, args);
        isDefaultPrevented = result.IsDefaultPrevented;
        return result.Output;
    }

    /// <summary>
    /// Emits and awaits every listener return value. The emit context for this call
    /// checks additional returned <see cref="Stop"/> values for default-prevention.
    /// </summary>
    public async Task<EventEmitResult> EmitAsync(string eventName, object? args = null)
    {
        List<HfsEventHandler>? snapshot;
        lock (_sync)
            snapshot = _listeners.TryGetValue(eventName, out var list) && list.Count > 0 ? [.. list] : null;

        if (snapshot is null)
            return new EventEmitResult { Output = [], IsDefaultPrevented = false };

        var context = new EventEmitContext { Event = eventName };
        var pending = new List<Task<object?>>();
        var syncOutput = new List<object?>();
        foreach (var handler in snapshot)
        {
            try
            {
                var result = handler(args, context);
                if (result is Task task)
                {
                    if (task is Task<object?> typed)
                        pending.Add(typed);
                    else
                        pending.Add(WrapTask(task));
                }
                else if (ReferenceEquals(result, Stop))
                    context.PreventDefault();
                else if (result is not null)
                    syncOutput.Add(result);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Event listener failed for '{eventName}': {ex.Message}");
            }
        }

        if (pending.Count > 0)
            syncOutput.AddRange(await Task.WhenAll(pending).ConfigureAwait(false));

        var prevented = context.IsDefaultPrevented || syncOutput.Any(x => ReferenceEquals(x, Stop));
        return new EventEmitResult { Output = syncOutput.Where(x => !ReferenceEquals(x, Stop)).ToList(), IsDefaultPrevented = prevented };
    }

    private static async Task<object?> WrapTask(Task task)
    {
        await task.ConfigureAwait(false);
        return null;
    }

    public bool AnyListener(string eventName)
    {
        lock (_sync)
            return _listeners.TryGetValue(eventName, out var list) && list.Count > 0;
    }

    public int ListenerCount(string eventName)
    {
        lock (_sync)
            return _listeners.TryGetValue(eventName, out var list) ? list.Count : 0;
    }

    public bool HasOtherListeners(string eventName, HfsEventHandler mine)
    {
        lock (_sync)
        {
            if (!_listeners.TryGetValue(eventName, out var list))
                return false;
            return list.Any(handler => !ReferenceEquals(handler, mine));
        }
    }

    /// <summary>Returns a task completing with the first emitted argument for the event.</summary>
    public Task<T?> OnceAsync<T>(string eventName)
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? off = null;
        off = On(eventName, new HfsEventHandler((args, _) =>
        {
            off?.Invoke();
            tcs.TrySetResult(args is T typed ? typed : default);
            return null;
        }));
        return tcs.Task;
    }

    /// <summary>Registers several handlers at once and returns a single unsubscriber.</summary>
    public Action Multi(IReadOnlyDictionary<string, HfsEventHandler> map, OnOptions? options = null)
    {
        var subs = new List<Action>();
        foreach (var (name, handler) in map)
        {
            foreach (var part in name.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                subs.Add(On(part, handler, options));
        }
        return () =>
        {
            foreach (var sub in subs)
                sub();
        };
    }

    private void Remove(string eventName, HfsEventHandler handler)
    {
        lock (_sync)
        {
            if (_listeners.TryGetValue(eventName, out var list))
            {
                list.Remove(handler);
                if (list.Count == 0)
                    _listeners.Remove(eventName);
            }
        }
        NotifyListenersChanged(eventName);
    }

    private void NotifyListenersChanged(string eventName)
    {
        List<Action<int>>? watchers;
        int count;
        lock (_sync)
        {
            count = _listeners.TryGetValue(eventName, out var list) ? list.Count : 0;
            watchers = _listenerWatchers.TryGetValue(eventName, out var w) && w.Count > 0 ? [.. w] : null;
        }
        if (watchers is null)
            return;
        foreach (var watcher in watchers)
        {
            try { watcher(count); }
            catch (Exception ex) { Console.Error.WriteLine($"Listener watcher failed for '{eventName}': {ex.Message}"); }
        }
    }
}
