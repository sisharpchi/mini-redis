using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Configuration;

internal enum EvictionPolicy
{
    NoEviction,
    Lru,
    Lfu
}

internal sealed record MemoryOptions(long MaxBytes = 0, EvictionPolicy Policy = EvictionPolicy.NoEviction)
{
    public const int MaxEntryBytes = 8 * 1024 * 1024;
    public const int MaxCollectionItems = 16_384;

    public static long Estimate(RedisEntry entry)
    {
        var header = 128L + entry.Key.Length;
        return header + (entry switch
        {
            StringEntry text => text.Value.Length,
            ListEntry list => list.Items.Sum(item => 40L + item.Length),
            HashEntry hash => hash.Fields.Sum(pair => 64L + pair.Key.Length + pair.Value.Length),
            SetEntry set => set.Members.Sum(member => 48L + member.Length),
            SortedSetEntry sorted => sorted.Members.Range(0, sorted.Members.Count - 1).Sum(item => 96L + item.Name.Length),
            _ => throw new InvalidOperationException("Unknown entry type.")
        });
    }

    public static bool EntryFits(RedisEntry entry)
    {
        var count = entry switch
        {
            ListEntry list => list.Items.Count,
            HashEntry hash => hash.Fields.Count,
            SetEntry set => set.Members.Count,
            SortedSetEntry sorted => sorted.Members.Count,
            _ => 1
        };
        return count <= MaxCollectionItems && Estimate(entry) <= MaxEntryBytes;
    }

    public bool MakeRoom(Keyspace keyspace, RedisEntry target, long now)
    {
        if (MaxBytes == 0)
            return true;

        var entries = keyspace.Entries.ToArray();
        foreach (var expired in entries.Where(entry => entry.IsExpired(now)))
            keyspace.Delete(expired);
        var live = entries.Where(entry => !entry.IsExpired(now)).ToArray();
        var excess = live.Sum(Estimate) - MaxBytes;
        if (excess <= 0)
            return true;
        if (Policy == EvictionPolicy.NoEviction)
            return false;

        var candidates = live.Where(entry => !ReferenceEquals(entry, target));
        var victims = Policy == EvictionPolicy.Lfu
            ? candidates.OrderBy(entry => Keyspace.EffectiveFrequency(entry, now)).ThenBy(entry => entry.LastAccess)
            : candidates.OrderBy(entry => entry.LastAccess);
        var selected = new List<RedisEntry>();
        foreach (var victim in victims)
        {
            selected.Add(victim);
            excess -= Estimate(victim);
            if (excess <= 0)
            {
                foreach (var entry in selected)
                    keyspace.Delete(entry);
                return true;
            }
        }
        return false;
    }
}
