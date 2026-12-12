using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Configuration;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Persistence;
using MiniRedis.Server.Replication;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Commands;

internal sealed partial class CommandProcessor
{
    private readonly Lock gate = new();
    private readonly Keyspace keyspace = new();
    private readonly CollectionCommands collections;
    private readonly TimeProvider clock;
    private readonly long startedAt;

    public CommandProcessor(TimeProvider clock, DurableStore? durability = null, MemoryOptions? memory = null,
        string? password = null, bool allowReplication = false, bool replica = false)
    {
        this.clock = clock;
        startedAt = clock.GetTimestamp();
        collections = new CollectionCommands(keyspace);
        this.durability = durability;
        this.memory = memory ?? new MemoryOptions();
        this.replica = replica;
        passwordHash = password is null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(password));
        if (allowReplication && !replica)
            replication = new ReplicationFeed();
        if (durability is not null)
        {
            offset = durability.Load(ApplyState);
            keyspace.TakeChanges();
            if (this.memory.MaxBytes > 0 && keyspace.Entries.Sum(MemoryOptions.Estimate) > this.memory.MaxBytes)
                throw new InvalidDataException("The restored data exceeds maxmemory.");
        }
    }

    public RespReply Execute(byte[][] arguments)
    {
        return Execute(arguments, session: null) ?? throw new InvalidOperationException("A client session is required.");
    }

    public void SweepExpired()
    {
        lock (gate)
        {
            CheckStorage();
            keyspace.SweepExpired(Now());
            Commit(keyspace.TakeChanges());
            try
            {
                durability?.FlushDue();
            }
            catch (IOException error)
            {
                FaultStorage(error);
                throw;
            }
        }
    }

    private RespReply Dispatch(string command, byte[][] args, long now)
    {
        var count = args.Length;
        switch (command)
        {
            case "PING":
                if (count == 1) return new RespReply.Simple("PONG");
                return count == 2 ? new RespReply.Bulk(args[1]) : WrongArgumentCount();
            case "ECHO":
                return count == 2 ? new RespReply.Bulk(args[1]) : WrongArgumentCount();
            case "GET":
                return count == 2 ? Get(args[1], now) : WrongArgumentCount();
            case "SET":
                return count >= 3 ? Set(args, now) : WrongArgumentCount();
            case "DEL":
                return count >= 2 ? CountKeys(args, now, delete: true) : WrongArgumentCount();
            case "EXISTS":
                return count >= 2 ? CountKeys(args, now, delete: false) : WrongArgumentCount();
            case "INCR":
                return count == 2 ? Increment(args[1], now, 1) : WrongArgumentCount();
            case "DECR":
                return count == 2 ? Increment(args[1], now, -1) : WrongArgumentCount();
            case "TYPE":
                return count == 2 ? Type(args[1], now) : WrongArgumentCount();
            case "KEYS":
                return count == 2 ? Keys(args[1], now) : WrongArgumentCount();
            case "EXPIRE":
                return count == 3 ? Expire(args[1], args[2], now, 1000) : WrongArgumentCount();
            case "PEXPIRE":
                return count == 3 ? Expire(args[1], args[2], now, 1) : WrongArgumentCount();
            case "TTL":
                return count == 2 ? TimeToLive(args[1], now, milliseconds: false) : WrongArgumentCount();
            case "PTTL":
                return count == 2 ? TimeToLive(args[1], now, milliseconds: true) : WrongArgumentCount();
            case "PERSIST":
                return count == 2 ? Persist(args[1], now) : WrongArgumentCount();
            case "LPUSH":
                return count >= 3 ? collections.Push(args, now, left: true) : WrongArgumentCount();
            case "RPUSH":
                return count >= 3 ? collections.Push(args, now, left: false) : WrongArgumentCount();
            case "LPOP":
                return count == 2 ? collections.Pop(args[1], now, left: true) : WrongArgumentCount();
            case "RPOP":
                return count == 2 ? collections.Pop(args[1], now, left: false) : WrongArgumentCount();
            case "LRANGE":
                if (count != 4)
                    return WrongArgumentCount();
                if (!TryInteger(args[2], out var first) || !TryInteger(args[3], out var last))
                    return Error("value is not an integer or out of range");
                return collections.ListRange(args[1], now, first, last);
            case "HSET":
                return count >= 4 && count % 2 == 0 ? collections.SetFields(args, now) : WrongArgumentCount();
            case "HGET":
                return count == 3 ? collections.GetField(args[1], args[2], now) : WrongArgumentCount();
            case "HDEL":
                return count >= 3 ? collections.DeleteFields(args, now) : WrongArgumentCount();
            case "HGETALL":
                return count == 2 ? collections.GetFields(args[1], now) : WrongArgumentCount();
            case "SADD":
                return count >= 3 ? collections.AddSetMembers(args, now) : WrongArgumentCount();
            case "SREM":
                return count >= 3 ? collections.RemoveSetMembers(args, now) : WrongArgumentCount();
            case "SMEMBERS":
                return count == 2 ? collections.GetSetMembers(args[1], now) : WrongArgumentCount();
            case "SISMEMBER":
                return count == 3 ? collections.HasSetMember(args[1], args[2], now) : WrongArgumentCount();
            case "ZADD":
                return count >= 4 && count % 2 == 0 ? AddMembers(args, now) : WrongArgumentCount();
            case "ZREM":
                return count >= 3 ? RemoveMembers(args, now) : WrongArgumentCount();
            case "ZCARD":
                return count == 2 ? CountMembers(args[1], now) : WrongArgumentCount();
            case "ZSCORE":
                return count == 3 ? ReadMember(args[1], args[2], now, rank: false) : WrongArgumentCount();
            case "ZRANK":
                return count == 3 ? ReadMember(args[1], args[2], now, rank: true) : WrongArgumentCount();
            case "ZRANGE":
                return count is 4 or 5 ? RangeByRank(args, now) : WrongArgumentCount();
            case "ZQUERY":
                return count == 6 ? Query(args, now) : WrongArgumentCount();
            default:
                return Error("unknown command");
        }
    }

    private long Now() => clock.GetElapsedTime(startedAt).Ticks / TimeSpan.TicksPerMillisecond;

    private RespReply Get(byte[] key, long now) => keyspace.Find(key, now) switch
    {
        null => new RespReply.Bulk(null),
        StringEntry entry => new RespReply.Bulk(entry.Value),
        _ => WrongType()
    };

    private RespReply Set(byte[][] arguments, long now)
    {
        long? deadline = null;
        string? condition = null;
        for (var i = 3; i < arguments.Length; i++)
        {
            var option = CommandName(arguments[i]);
            switch (option)
            {
                case "NX" or "XX" when condition is null:
                    condition = option;
                    break;
                case "EX" or "PX" when deadline is null && i + 1 < arguments.Length:
                    var multiplier = option == "EX" ? 1000 : 1;
                    if (!TryInteger(arguments[++i], out var amount) || amount <= 0
                        || !TryDeadline(now, amount, multiplier, out var expiresAt))
                        return Error("invalid expire time in 'set' command");
                    deadline = expiresAt;
                    break;
                default:
                    return Error("syntax error");
            }
        }

        var oldEntry = keyspace.Find(arguments[1], now);
        if ((condition == "NX" && oldEntry is not null) || (condition == "XX" && oldEntry is null))
            return new RespReply.Bulk(null);
        if (oldEntry is not null)
            keyspace.Delete(oldEntry);
        var entry = new StringEntry(arguments[1], arguments[2]);
        keyspace.Add(entry);
        if (deadline is { } value)
            keyspace.SetExpiration(entry, value);
        return new RespReply.Simple("OK");
    }

    private RespReply CountKeys(byte[][] arguments, long now, bool delete)
    {
        var count = 0;
        foreach (var key in arguments.AsSpan(1))
        {
            if (keyspace.Find(key, now) is not { } entry)
                continue;
            if (delete)
                keyspace.Delete(entry);
            count++;
        }
        return new RespReply.Integer(count);
    }

    private RespReply Increment(byte[] key, long now, int delta)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
        {
            keyspace.Add(new StringEntry(key, delta == 1 ? "1"u8.ToArray() : "-1"u8.ToArray()));
            return new RespReply.Integer(delta);
        }
        if (entry is not StringEntry text)
            return WrongType();
        if (!TryInteger(text.Value, out var number) || (delta > 0 && number == long.MaxValue)
            || (delta < 0 && number == long.MinValue))
            return Error("value is not an integer or out of range");

        number += delta;
        text.Value = Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture));
        keyspace.Changed(text);
        return new RespReply.Integer(number);
    }

    private RespReply Type(byte[] key, long now) => new RespReply.Simple(keyspace.Find(key, now)?.Kind ?? "none");

    private RespReply Keys(byte[] pattern, long now)
    {
        if (!pattern.AsSpan().SequenceEqual("*"u8))
            return Error("only the '*' key pattern is supported");
        var result = new List<RespReply>();
        foreach (var key in keyspace.LiveKeys(now))
            result.Add(new RespReply.Bulk(key));
        return new RespReply.Array(result);
    }

    private RespReply Expire(byte[] key, byte[] input, long now, int multiplier)
    {
        if (!TryInteger(input, out var amount) || !TryDeadline(now, amount, multiplier, out var deadline))
            return Error("invalid expire time");
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Integer(0);
        if (amount <= 0)
            keyspace.Delete(entry);
        else
            keyspace.SetExpiration(entry, deadline);
        return new RespReply.Integer(1);
    }

    private RespReply TimeToLive(byte[] key, long now, bool milliseconds)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Integer(-2);
        if (!entry.HasExpiration)
            return new RespReply.Integer(-1);
        var remaining = entry.ExpiresAt - now;
        var seconds = remaining / 1000 + (remaining % 1000 >= 500 ? 1 : 0);
        return new RespReply.Integer(milliseconds ? remaining : seconds);
    }

    private RespReply Persist(byte[] key, long now)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null || !entry.HasExpiration)
            return new RespReply.Integer(0);
        keyspace.ClearExpiration(entry);
        return new RespReply.Integer(1);
    }

    private RespReply AddMembers(byte[][] arguments, long now)
    {
        var members = new ScoredMember[(arguments.Length - 2) / 2];
        for (var i = 0; i < members.Length; i++)
        {
            var scoreIndex = 2 + (i * 2);
            if (!TryScore(arguments[scoreIndex], out var score))
                return Error("value is not a valid float");
            members[i] = new ScoredMember(arguments[scoreIndex + 1], score);
        }

        var entry = keyspace.Find(arguments[1], now);
        if (entry is null)
        {
            entry = new SortedSetEntry(arguments[1]);
            keyspace.Add(entry);
        }
        if (entry is not SortedSetEntry sorted)
            return WrongType();

        var added = 0;
        var changed = false;
        foreach (var member in members)
        {
            changed |= !sorted.Members.TryGetScore(member.Name, out var previous) || previous != member.Score;
            if (sorted.Members.Add(member))
                added++;
        }
        if (changed)
            keyspace.Changed(sorted);
        return new RespReply.Integer(added);
    }

    private RespReply RemoveMembers(byte[][] arguments, long now)
    {
        var entry = keyspace.Find(arguments[1], now);
        if (entry is null)
            return new RespReply.Integer(0);
        if (entry is not SortedSetEntry sorted)
            return WrongType();

        var removed = 0;
        foreach (var member in arguments.AsSpan(2))
        {
            if (sorted.Members.Remove(member))
                removed++;
        }
        if (sorted.Members.Count == 0)
            keyspace.Delete(sorted);
        else if (removed > 0)
            keyspace.Changed(sorted);
        return new RespReply.Integer(removed);
    }

    private RespReply CountMembers(byte[] key, long now) => keyspace.Find(key, now) switch
    {
        null => new RespReply.Integer(0),
        SortedSetEntry sorted => new RespReply.Integer(sorted.Members.Count),
        _ => WrongType()
    };

    private RespReply ReadMember(byte[] key, byte[] member, long now, bool rank)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Bulk(null);
        if (entry is not SortedSetEntry sorted)
            return WrongType();
        if (!sorted.Members.TryGetScore(member, out var score))
            return new RespReply.Bulk(null);

        return rank
            ? new RespReply.Integer(sorted.Members.LowerBoundRank(new ScoredMember(member, score)))
            : ScoreReply(score);
    }

    private RespReply RangeByRank(byte[][] arguments, long now)
    {
        if (!TryInteger(arguments[2], out var start) || !TryInteger(arguments[3], out var end))
            return Error("value is not an integer or out of range");
        var withScores = arguments.Length == 5;
        if (withScores && CommandName(arguments[4]) != "WITHSCORES")
            return Error("syntax error");

        var entry = keyspace.Find(arguments[1], now);
        if (entry is null)
            return new RespReply.Array([]);
        if (entry is not SortedSetEntry sorted)
            return WrongType();

        var range = IndexRange.FromRedis(start, end, sorted.Members.Count);
        return range is { } indices
            ? RangeReply(sorted.Members, indices.Start, indices.Stop, withScores)
            : new RespReply.Array([]);
    }

    private RespReply Query(byte[][] arguments, long now)
    {
        if (!TryScore(arguments[2], out var score))
            return Error("value is not a valid float");
        if (!TryInteger(arguments[4], out var offset) || !TryInteger(arguments[5], out var limit))
            return Error("value is not an integer or out of range");

        var entry = keyspace.Find(arguments[1], now);
        if (entry is null)
            return new RespReply.Array([]);
        if (entry is not SortedSetEntry sorted)
            return WrongType();
        if (limit <= 0)
            return new RespReply.Array([]);

        var set = sorted.Members;
        var bound = set.LowerBoundRank(new ScoredMember(arguments[3], score));
        if (bound == set.Count || offset < -bound || offset >= set.Count - bound)
            return new RespReply.Array([]);
        var start = bound + (int)offset;
        var end = start + (int)Math.Min(limit, set.Count - start) - 1;
        return RangeReply(set, start, end, withScores: true);
    }

    private static RespReply RangeReply(SortedMembers set, int start, int end, bool withScores)
    {
        var items = new List<RespReply>();
        foreach (var member in set.Range(start, end))
        {
            items.Add(new RespReply.Bulk(member.Name));
            if (withScores)
                items.Add(ScoreReply(member.Score));
        }
        return new RespReply.Array(items);
    }

    private static RespReply.Bulk ScoreReply(double score)
    {
        var text = score switch
        {
            double.PositiveInfinity => "inf",
            double.NegativeInfinity => "-inf",
            0 => "0",
            _ => score.ToString("R", CultureInfo.InvariantCulture)
        };
        return new RespReply.Bulk(Encoding.ASCII.GetBytes(text));
    }

    private static bool TryScore(byte[] input, out double score)
    {
        var text = input.Length is 3 or 4 ? CommandName(input) : "";
        if (text is "INF" or "+INF" or "-INF")
        {
            score = text == "-INF" ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }
        return Utf8Parser.TryParse(input, out score, out var consumed)
            && consumed == input.Length && double.IsFinite(score);
    }

    private static bool TryInteger(byte[] input, out long number)
    {
        if (!Utf8Parser.TryParse(input, out number, out var consumed) || consumed != input.Length)
            return false;

        // An integer has no plus sign or leading zeroes.
        return ((char)input[0]) switch
        {
            '+' => false,
            '0' => input.Length == 1,
            '-' => input[1] != '0',
            _ => true
        };
    }

    private static bool TryDeadline(long now, long amount, int multiplier, out long deadline)
    {
        deadline = now;
        if (amount <= 0)
            return true;
        if (amount > (long.MaxValue - now) / multiplier)
            return false;
        deadline = now + (amount * multiplier);
        return true;
    }

    private static string CommandName(byte[] bytes) => Encoding.ASCII.GetString(bytes).ToUpperInvariant();

    private static RespReply.Error Error(string message) => new($"ERR {message}");

    private static RespReply.Error WrongArgumentCount() => Error("wrong number of arguments");

    internal static RespReply.Error WrongType() => new("WRONGTYPE Operation against a key holding the wrong kind of value");
}
