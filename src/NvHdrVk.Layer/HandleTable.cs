namespace NvHdrVk.Layer;

/// <summary>
/// The layer's state for each live instance or device, found by the loader's dispatch key. Reading takes no lock and
/// allocates nothing: a reader sees one array, whole, and scans it (a process has one or two devices). Adding and
/// removing copy the array under a lock; they happen when an instance or device is created or destroyed.
/// </summary>
internal sealed class HandleTable<T>
    where T : class
{
    private readonly Lock _writers = new();
    private Entry[] _entries = [];

    public int Count => Volatile.Read(ref _entries).Length;

    public T? Find(nint key)
    {
        var entries = Volatile.Read(ref _entries);
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].Key == key)
            {
                return entries[i].Value;
            }
        }

        return null;
    }

    /// <summary>Everything in the table at this moment, in a new array: for looking through now and then, not at every present.</summary>
    public T[] Values()
    {
        var entries = Volatile.Read(ref _entries);
        var values = new T[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            values[i] = entries[i].Value;
        }

        return values;
    }

    /// <summary>The only entry, when there is exactly one.</summary>
    public T? Only()
    {
        var entries = Volatile.Read(ref _entries);
        return entries.Length == 1 ? entries[0].Value : null;
    }

    /// <summary>
    /// Adds an entry. One already there under the same key is replaced and returned: the loader reuses a key once its
    /// instance or device has gone, so an old entry under a new handle's key is one whose destruction was never seen.
    /// </summary>
    public T? Add(nint key, T value)
    {
        lock (_writers)
        {
            var old = _entries;
            var at = IndexOf(old, key);
            var replaced = at >= 0 ? old[at].Value : null;
            var next = new Entry[at >= 0 ? old.Length : old.Length + 1];
            old.CopyTo(next, 0);
            next[at >= 0 ? at : old.Length] = new Entry(key, value);
            Volatile.Write(ref _entries, next);
            return replaced;
        }
    }

    public T? Remove(nint key)
    {
        lock (_writers)
        {
            var old = _entries;
            var at = IndexOf(old, key);
            if (at < 0)
            {
                return null;
            }

            var next = new Entry[old.Length - 1];
            Array.Copy(old, 0, next, 0, at);
            Array.Copy(old, at + 1, next, at, old.Length - at - 1);
            Volatile.Write(ref _entries, next);
            return old[at].Value;
        }
    }

    /// <summary>Takes every entry out and returns their values: for when the owner of them all goes away.</summary>
    public T[] RemoveAll()
    {
        lock (_writers)
        {
            var old = _entries;
            Volatile.Write(ref _entries, []);
            return Array.ConvertAll(old, static e => e.Value);
        }
    }

    private static int IndexOf(Entry[] entries, nint key)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].Key == key)
            {
                return i;
            }
        }

        return -1;
    }

    private readonly record struct Entry(nint Key, T Value);
}
