using System.Text.Json;
using System.Text.Json.Serialization;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Persistence;

internal sealed record StateRecord(int Version, long Offset, bool Snapshot, KeyChange[] Changes)
{
    public const int CurrentVersion = 1;
}

internal sealed record KeyChange(byte[] Key, SavedValue? Value);

internal sealed record SavedValue(string Kind, long? Deadline, byte[][] Items, ScoredMember[] Scores)
{
    public static SavedValue From(RedisEntry entry, long now, long unixNow)
    {
        long? deadline = null;
        if (entry.HasExpiration)
            deadline = AddTime(unixNow, Math.Max(0, entry.ExpiresAt - now));
        return entry switch
        {
            StringEntry text => new("string", deadline, [text.Value], []),
            ListEntry list => new("list", deadline, list.Items.ToArray(), []),
            HashEntry hash => new("hash", deadline, Flatten(hash.Fields), []),
            SetEntry set => new("set", deadline, set.Members.ToArray(), []),
            SortedSetEntry sorted => new("zset", deadline, [], sorted.Members.Range(0, sorted.Members.Count - 1).ToArray()),
            _ => throw new InvalidOperationException("Unknown entry type.")
        };
    }

    public RedisEntry Create(byte[] key)
    {
        if (Items is null || Scores is null || Items.Any(item => item is null)
            || (Kind != "zset" && Scores.Length != 0))
            throw new InvalidDataException("Invalid stored value.");

        switch (Kind)
        {
            case "string" when Items.Length == 1:
                return new StringEntry(key, Items[0]);
            case "list" when Items.Length > 0:
                var list = new ListEntry(key);
                foreach (var item in Items)
                    list.Items.AddLast(item);
                return list;
            case "hash" when Items.Length > 0 && Items.Length % 2 == 0:
                var hash = new HashEntry(key);
                for (var i = 0; i < Items.Length; i += 2)
                {
                    if (!hash.Fields.TryAdd(Items[i], Items[i + 1]))
                        throw new InvalidDataException("Duplicate stored hash field.");
                }
                return hash;
            case "set" when Items.Length > 0:
                var set = new SetEntry(key);
                foreach (var item in Items)
                {
                    if (!set.Members.Add(item))
                        throw new InvalidDataException("Duplicate stored set member.");
                }
                return set;
            case "zset" when Items.Length == 0 && Scores.Length > 0:
                var sorted = new SortedSetEntry(key);
                foreach (var member in Scores)
                {
                    if (member.Name is null || double.IsNaN(member.Score) || !sorted.Members.Add(member))
                        throw new InvalidDataException("Invalid stored sorted-set member.");
                }
                return sorted;
            default:
                throw new InvalidDataException("Invalid stored entry type or contents.");
        }
    }

    public static long AddTime(long time, long duration) =>
        duration > 0 && time > long.MaxValue - duration ? long.MaxValue : time + duration;

    private static byte[][] Flatten(Dictionary<byte[], byte[]> fields)
    {
        var items = new List<byte[]>(fields.Count * 2);
        foreach (var (field, value) in fields)
        {
            items.Add(field);
            items.Add(value);
        }
        return items.ToArray();
    }
}

internal static class StateCodec
{
    public const int MaximumRecordBytes = 128 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static byte[] Encode(StateRecord record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        if (bytes.Length > MaximumRecordBytes)
            throw new IOException("The state record exceeds 128 MiB.");
        return bytes;
    }

    public static StateRecord Decode(byte[] bytes)
    {
        try
        {
            var record = JsonSerializer.Deserialize<StateRecord>(bytes, JsonOptions);
            if (record is null || record.Version != StateRecord.CurrentVersion || record.Offset < 0
                || record.Changes is null || record.Changes.Any(change => change?.Key is null)
                || (record.Snapshot && record.Changes.Any(change => change.Value is null)))
                throw new InvalidDataException("Invalid state record or unsupported format version.");
            return record;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The state record contains invalid JSON.", error);
        }
    }
}
