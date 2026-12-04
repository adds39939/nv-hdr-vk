namespace NvHdrVk.Core.Threading;

/// <summary>One published value and its place in the sequence of publications.</summary>
public sealed class Snapshot<T>
    where T : class
{
    internal Snapshot(T value, long version)
    {
        Value = value;
        Version = version;
    }

    public T Value { get; }

    /// <summary>1 for the value the publisher was created with, one more for each publication since.</summary>
    public long Version { get; }
}

/// <summary>
/// Hands an immutable value from the threads that change it to the threads that use it. A reader takes
/// <see cref="Current"/>, one volatile read that never blocks or allocates, and uses that object for the whole frame; it
/// can tell a change by the reference or by <see cref="Snapshot{T}.Version"/>. Writers replace the value whole; they may
/// be on any thread, and when two publish at once both publications happen, one after the other.
/// </summary>
public sealed class SnapshotPublisher<T>
    where T : class
{
    private Snapshot<T> _current;

    public SnapshotPublisher(T initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _current = new Snapshot<T>(initial, 1);
    }

    /// <summary>The latest publication.</summary>
    public Snapshot<T> Current => Volatile.Read(ref _current);

    /// <summary>Replaces the value, whatever it was. Returns the new snapshot.</summary>
    public Snapshot<T> Publish(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        while (true)
        {
            var seen = Volatile.Read(ref _current);
            var next = new Snapshot<T>(value, seen.Version + 1);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _current, next, seen), seen))
            {
                return next;
            }
        }
    }

    /// <summary>
    /// Replaces the value with one computed from the current one, so that two writers changing different parts both take
    /// effect. <paramref name="change"/> may run more than once and must have no side effects; returning the value it
    /// was given publishes nothing.
    /// </summary>
    public Snapshot<T> Update<TArg>(Func<T, TArg, T> change, TArg argument)
    {
        ArgumentNullException.ThrowIfNull(change);
        while (true)
        {
            var seen = Volatile.Read(ref _current);
            var value = change(seen.Value, argument);
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(value, seen.Value))
            {
                return seen;
            }

            var next = new Snapshot<T>(value, seen.Version + 1);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _current, next, seen), seen))
            {
                return next;
            }
        }
    }
}
