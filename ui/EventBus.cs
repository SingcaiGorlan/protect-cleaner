namespace ProtectCleaner;

/// <summary>
/// Lightweight publish/subscribe hub. Modules publish events; UI, CLI and services subscribe
/// without knowing each other. Subscribers may request delivery on the thread that subscribed
/// (for WPF that is the dispatcher thread via <see cref="SynchronizationContext"/>).
/// </summary>
public sealed class EventBus
{
    public static EventBus Default { get; } = new();

    private sealed class Subscription
    {
        public required Action<object> Handler { get; init; }
        public SynchronizationContext? Context { get; init; }
    }

    private sealed class Unsubscriber : IDisposable
    {
        private readonly EventBus _bus;
        private readonly Type _type;
        private readonly Subscription _sub;
        private bool _disposed;
        public Unsubscriber(EventBus bus, Type type, Subscription sub) { _bus = bus; _type = type; _sub = sub; }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _bus.Remove(_type, _sub);
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<Type, List<Subscription>> _subscriptions = new();

    public IDisposable Subscribe<T>(Action<T> handler, bool onUiThread = false)
    {
        var sub = new Subscription
        {
            Handler = e => handler((T)e),
            Context = onUiThread ? SynchronizationContext.Current : null,
        };
        lock (_sync)
        {
            if (!_subscriptions.TryGetValue(typeof(T), out var list))
            {
                list = new List<Subscription>();
                _subscriptions[typeof(T)] = list;
            }
            list.Add(sub);
        }
        return new Unsubscriber(this, typeof(T), sub);
    }

    public void Publish<T>(T evt)
    {
        List<Subscription> snapshot;
        lock (_sync)
        {
            if (!_subscriptions.TryGetValue(typeof(T), out var list) || list.Count == 0) return;
            snapshot = new List<Subscription>(list);
        }

        foreach (var sub in snapshot)
        {
            if (sub.Context is not null && !ReferenceEquals(SynchronizationContext.Current, sub.Context))
            {
                var captured = sub;
                var payload = (object)evt!;
                sub.Context.Post(_ => SafeInvoke(captured, payload), null);
            }
            else
            {
                SafeInvoke(sub, evt!);
            }
        }
    }

    private static void SafeInvoke(Subscription sub, object evt)
    {
        try { sub.Handler(evt); }
        catch { /* a broken subscriber must never break the publisher */ }
    }

    private void Remove(Type type, Subscription sub)
    {
        lock (_sync)
        {
            if (_subscriptions.TryGetValue(type, out var list))
            {
                list.Remove(sub);
                if (list.Count == 0) _subscriptions.Remove(type);
            }
        }
    }
}

// ------------------------- Event payloads -------------------------

public sealed record LogMessage(string Text);
public sealed record ScanStarted;
public sealed record ScanCompleted(IReadOnlyList<ScanItem> Items, long ElapsedMs);
public sealed record CleanStarted(int Count);
public sealed record CleanProgress(int Index, int Total, string ItemName, string Message);
public sealed record ItemCleaned(string Name, bool RebootRequired);
public sealed record CleanCompleted(bool RebootRequired, int CleanedCount);
public sealed record DriverStatusChanged(bool Available, string Text);
public sealed record ThemeChanged(string ThemeId, bool Compact);
