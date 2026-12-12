namespace MiniRedis.Server.Storage;

// The command processor holds its lock whenever it uses the keyspace.
internal sealed class Keyspace
{
    private const int SweepBatchSize = 128;
    private readonly HashTable<RedisEntry> entries = new();
    private readonly ExpirationHeap expirations = new();
    private readonly HashSet<byte[]> changes = new(BinaryKeyComparer.Instance);
    private long accessOrder;

    public RedisEntry? Find(byte[] key, long now)
    {
        var entry = entries.Get(key);
        if (entry is null)
            return null;
        if (entry.IsExpired(now))
        {
            Delete(entry);
            return null;
        }
        RecordAccess(entry, now);
        return entry;
    }

    public RedisEntry? GetStored(byte[] key) => entries.Get(key);

    public IEnumerable<RedisEntry> Entries => entries.Values();

    public void Add(RedisEntry entry)
    {
        entry.LastAccess = ++accessOrder;
        entries.Add(entry.Key, entry);
        Changed(entry);
    }

    public void Delete(RedisEntry entry)
    {
        expirations.Remove(entry);
        if (entries.Remove(entry.Key))
            Changed(entry);
    }

    public void SetExpiration(RedisEntry entry, long deadline)
    {
        expirations.Set(entry, deadline);
        Changed(entry);
    }

    public void ClearExpiration(RedisEntry entry)
    {
        expirations.Remove(entry);
        Changed(entry);
    }

    public void Changed(RedisEntry entry) => changes.Add(entry.Key);

    public byte[][] TakeChanges()
    {
        if (changes.Count == 0)
            return [];
        var result = changes.ToArray();
        changes.Clear();
        return result;
    }

    public static int EffectiveFrequency(RedisEntry entry, long now)
    {
        var minutes = Math.Max(0, now / 60_000 - entry.FrequencyEpoch);
        return (int)Math.Max(0, entry.Frequency - minutes);
    }

    private void RecordAccess(RedisEntry entry, long now)
    {
        entry.LastAccess = ++accessOrder;
        entry.Frequency = Math.Min(255, EffectiveFrequency(entry, now) + 1);
        entry.FrequencyEpoch = now / 60_000;
    }

    public IEnumerable<byte[]> LiveKeys(long now)
    {
        foreach (var entry in entries.Values())
        {
            if (!entry.IsExpired(now))
                yield return entry.Key;
        }
    }

    public void SweepExpired(long now)
    {
        for (var count = 0; count < SweepBatchSize; count++)
        {
            var next = expirations.Earliest;
            if (next is null || !next.IsExpired(now))
                return;
            Delete(next);
        }
    }
}
