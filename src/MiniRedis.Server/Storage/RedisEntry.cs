namespace MiniRedis.Server.Storage;

internal abstract class RedisEntry(byte[] key)
{
    public abstract string Kind { get; }
    public byte[] Key { get; } = key;
    public long ExpiresAt { get; set; }
    public int HeapIndex { get; set; } = -1;
    public long LastAccess { get; set; }
    public int Frequency { get; set; }
    public long FrequencyEpoch { get; set; }

    public bool HasExpiration => HeapIndex >= 0;

    public bool IsExpired(long now) => HasExpiration && ExpiresAt <= now;
}

internal sealed class StringEntry(byte[] key, byte[] value) : RedisEntry(key)
{
    public override string Kind => "string";
    public byte[] Value { get; set; } = value;
}

internal sealed class ListEntry(byte[] key) : RedisEntry(key)
{
    public override string Kind => "list";
    public LinkedList<byte[]> Items { get; } = new();
}

internal sealed class HashEntry(byte[] key) : RedisEntry(key)
{
    public override string Kind => "hash";
    public Dictionary<byte[], byte[]> Fields { get; } = new(BinaryKeyComparer.Instance);
}

internal sealed class SetEntry(byte[] key) : RedisEntry(key)
{
    public override string Kind => "set";
    public HashSet<byte[]> Members { get; } = new(BinaryKeyComparer.Instance);
}

internal sealed class SortedSetEntry(byte[] key) : RedisEntry(key)
{
    public override string Kind => "zset";
    public SortedMembers Members { get; } = new();
}
