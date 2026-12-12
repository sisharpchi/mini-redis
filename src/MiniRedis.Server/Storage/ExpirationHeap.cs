namespace MiniRedis.Server.Storage;

internal sealed class ExpirationHeap
{
    private readonly List<RedisEntry> entries = [];

    public RedisEntry? Earliest => entries.Count == 0 ? null : entries[0];

    public void Set(RedisEntry entry, long deadline)
    {
        entry.ExpiresAt = deadline;
        if (entry.HeapIndex < 0)
        {
            entry.HeapIndex = entries.Count;
            entries.Add(entry);
        }
        Repair(entry.HeapIndex);
    }

    public void Remove(RedisEntry entry)
    {
        var index = entry.HeapIndex;
        if (index < 0)
            return;

        Swap(index, entries.Count - 1);
        entries.RemoveAt(entries.Count - 1);
        entry.HeapIndex = -1;
        if (index < entries.Count)
            Repair(index);
    }

    private void Repair(int index)
    {
        if (index > 0 && Earlier(index, Parent(index)))
        {
            while (index > 0 && Earlier(index, Parent(index)))
            {
                var parent = Parent(index);
                Swap(index, parent);
                index = parent;
            }
            return;
        }

        // Indices below Count / 2 are the only nodes with children.
        while (index < entries.Count / 2)
        {
            var child = (2 * index) + 1;
            if (child + 1 < entries.Count && Earlier(child + 1, child))
                child++;
            if (!Earlier(child, index))
                return;
            Swap(index, child);
            index = child;
        }
    }

    private bool Earlier(int left, int right) => entries[left].ExpiresAt < entries[right].ExpiresAt;

    private static int Parent(int index) => (index - 1) / 2;

    private void Swap(int first, int second)
    {
        (entries[first], entries[second]) = (entries[second], entries[first]);
        entries[first].HeapIndex = first;
        entries[second].HeapIndex = second;
    }
}
