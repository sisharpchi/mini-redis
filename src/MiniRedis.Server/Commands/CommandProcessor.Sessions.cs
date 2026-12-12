using System.Security.Cryptography;
using MiniRedis.Protocol;
using MiniRedis.Server.Configuration;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Persistence;
using MiniRedis.Server.PubSub;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Commands;

internal sealed partial class CommandProcessor
{
    private readonly byte[]? passwordHash;
    private readonly HashSet<ClientSession> sessions = [];
    private readonly SubscriptionHub subscriptions = new();
    private readonly Dictionary<byte[], HashSet<ClientSession>> watches = new(BinaryKeyComparer.Instance);

    public void Connect(ClientSession session)
    {
        lock (gate)
            sessions.Add(session);
    }

    public void Disconnect(ClientSession session)
    {
        lock (gate)
        {
            sessions.Remove(session);
            subscriptions.Disconnect(session);
            ClearTransaction(session);
        }
    }

    public RespReply? Execute(byte[][] arguments, ClientSession? session)
    {
        var name = CommandName(arguments[0]);
        lock (gate)
        {
            CheckStorage();
            var changes = new HashSet<byte[]>(BinaryKeyComparer.Instance);
            var reply = ExecuteSession(name, arguments, session, changes);
            CollectChanges(changes);
            if (changes.Count > 0)
                Commit(changes.ToArray());
            return reply;
        }
    }

    private RespReply? ExecuteSession(string name, byte[][] args, ClientSession? session, HashSet<byte[]> changes)
    {
        var now = Now();
        if (session is null)
            return Apply(name, args, now, changes);

        if (name == "AUTH")
            return Authorize(session, args);
        if (passwordHash is not null && !session.Authenticated)
            return new RespReply.Error("NOAUTH Authentication required.");

        if (session.Subscriptions.Count > 0)
        {
            switch (name)
            {
                case "PING" when args.Length <= 2:
                    session.SendPush(new RespReply.Array([new RespReply.Bulk("pong"u8.ToArray()),
                        new RespReply.Bulk(args.Length == 2 ? args[1] : [])]));
                    return null;
                case "SUBSCRIBE" or "UNSUBSCRIBE":
                    break;
                default:
                    return Error("only SUBSCRIBE, UNSUBSCRIBE and PING are allowed in subscribed mode");
            }
        }

        switch (name)
        {
            case "MULTI":
                if (args.Length != 1)
                    return WrongArgumentCount();
                if (session.Transaction is not null)
                    return Error("MULTI calls can not be nested");
                session.Transaction = [];
                return new RespReply.Simple("OK");
            case "EXEC":
                return args.Length == 1 ? ExecuteTransaction(session, now, changes) : WrongArgumentCount();
            case "DISCARD":
                if (args.Length != 1)
                    return WrongArgumentCount();
                if (session.Transaction is null)
                    return Error("DISCARD without MULTI");
                ClearTransaction(session);
                return new RespReply.Simple("OK");
            case "WATCH":
                if (args.Length < 2)
                    return WrongArgumentCount();
                if (session.Transaction is not null)
                    return Error("WATCH inside MULTI is not allowed");
                return Watch(session, args, now, changes);
            case "UNWATCH" when session.Transaction is null:
                if (args.Length != 1)
                    return WrongArgumentCount();
                RemoveWatches(session);
                return new RespReply.Simple("OK");
        }

        if (session.Transaction is { } queue)
        {
            var known = ValidArity(name, args.Length);
            var bytes = args.Sum(arg => arg.Length + 16);
            if (known != true || queue.Count >= 128 || session.TransactionBytes + bytes > 4 * 1024 * 1024
                || (replica && IsWrite(name)))
            {
                session.TransactionError = true;
                return known is null ? Error("unknown command or command unavailable in MULTI")
                    : known == false ? WrongArgumentCount()
                    : replica && IsWrite(name) ? ReadOnly()
                    : Error("transaction queue exceeds the limit");
            }
            queue.Add(args);
            session.TransactionBytes += bytes;
            return new RespReply.Simple("QUEUED");
        }

        return name switch
        {
            "SUBSCRIBE" => args.Length >= 2 ? subscriptions.Subscribe(session, args) : WrongArgumentCount(),
            "UNSUBSCRIBE" => subscriptions.Unsubscribe(session, args),
            "MR.SYNC" => args.Length == 3 ? Sync(session, args) : WrongArgumentCount(),
            "PUBLISH" => args.Length == 3 ? new RespReply.Integer(subscriptions.Publish(args[1], args[2])) : WrongArgumentCount(),
            "UNWATCH" => WrongArgumentCount(),
            _ => Apply(name, args, now, changes)
        };
    }

    private RespReply Apply(string name, byte[][] args, long now, HashSet<byte[]> changes)
    {
        if (replica && IsWrite(name))
            return ReadOnly();
        if (name == "SAVE")
            return args.Length == 1 ? Save() : WrongArgumentCount();
        if (name == "INFO")
            return args.Length <= 2 ? Info() : WrongArgumentCount();
        if (name == "CONFIG")
            return ReadConfig(args);
        if (name == "CLIENT" && args.Length == 4 && CommandName(args[1]) == "SETINFO")
            return new RespReply.Simple("OK");
        if (name == "HELLO")
        {
            return args.Length == 2 && args[1].AsSpan().SequenceEqual("2"u8)
                ? new RespReply.Array([new RespReply.Bulk("server"u8.ToArray()), new RespReply.Bulk("miniredis"u8.ToArray()),
                    new RespReply.Bulk("proto"u8.ToArray()), new RespReply.Integer(2)])
                : new RespReply.Error("NOPROTO only RESP2 is supported");
        }

        if (!MayGrow(name) || ValidArity(name, args.Length) != true)
        {
            var reply = Dispatch(name, args, now);
            CollectChanges(changes);
            return reply;
        }

        var key = args[1];
        var existing = keyspace.Find(key, now);
        long? originalDeadline = existing is { HasExpiration: true } ? existing.ExpiresAt : null;
        CollectChanges(changes);
        var unix = UnixNow();
        // The original entry is needed only if enforcing a size or memory limit rejects this write.
        var before = existing is null ? null : SavedValue.From(existing, now, unix);
        var result = Dispatch(name, args, now);
        var after = keyspace.GetStored(key);
        if (result is not RespReply.Error && after is not null
            && (!MemoryOptions.EntryFits(after) || !memory.MakeRoom(keyspace, after, now)))
        {
            keyspace.Delete(after);
            if (before is not null)
            {
                var original = before.Create(key);
                keyspace.Add(original);
                if (existing is not null)
                {
                    original.LastAccess = existing.LastAccess;
                    original.Frequency = existing.Frequency;
                    original.FrequencyEpoch = existing.FrequencyEpoch;
                    if (originalDeadline is { } deadline)
                        keyspace.SetExpiration(original, deadline);
                }
            }
            CollectChanges(changes, except: key);
            return new RespReply.Error("OOM write exceeds the entry size or maxmemory limit");
        }
        CollectChanges(changes);
        return result;
    }

    private RespReply ExecuteTransaction(ClientSession session, long now, HashSet<byte[]> changes)
    {
        if (session.Transaction is not { } queue)
            return Error("EXEC without MULTI");
        foreach (var key in session.WatchedKeys)
            keyspace.Find(key, now);
        CollectChanges(changes);
        var failed = session.TransactionError;
        var conflict = session.WatchInvalidated;
        ClearTransaction(session);
        if (failed)
            return new RespReply.Error("EXECABORT Transaction discarded because of previous errors.");
        if (conflict)
            return new RespReply.NullArray();

        var replies = new List<RespReply>(queue.Count);
        foreach (var command in queue)
        {
            var name = CommandName(command[0]);
            if (name == "UNWATCH")
                replies.Add(new RespReply.Simple("OK"));
            else if (name == "PUBLISH")
                replies.Add(new RespReply.Integer(subscriptions.Publish(command[1], command[2])));
            else
                replies.Add(Apply(name, command, now, changes));
        }
        return new RespReply.Array(replies);
    }

    private RespReply Watch(ClientSession session, byte[][] args, long now, HashSet<byte[]> changes)
    {
        if (session.WatchedKeys.Count + args.Length - 1 > 1024)
            return Error("watch count exceeds the limit");
        foreach (var key in args.AsSpan(1))
            keyspace.Find(key, now);
        CollectChanges(changes);
        foreach (var key in args.AsSpan(1))
        {
            if (!watches.TryGetValue(key, out var listeners))
            {
                listeners = [];
                watches.Add(key, listeners);
            }
            listeners.Add(session);
            session.WatchedKeys.Add(key);
        }
        return new RespReply.Simple("OK");
    }

    private void ClearTransaction(ClientSession session)
    {
        session.Transaction = null;
        session.TransactionBytes = 0;
        session.TransactionError = false;
        RemoveWatches(session);
    }

    private void RemoveWatches(ClientSession session)
    {
        foreach (var key in session.WatchedKeys)
        {
            var listeners = watches[key];
            listeners.Remove(session);
            if (listeners.Count == 0)
                watches.Remove(key);
        }
        session.WatchedKeys.Clear();
        session.WatchInvalidated = false;
    }

    private void CollectChanges(HashSet<byte[]> changes, byte[]? except = null)
    {
        foreach (var key in keyspace.TakeChanges())
        {
            if (except is not null && BinaryKeyComparer.Instance.Equals(key, except))
                continue;
            changes.Add(key);
            InvalidateWatch(key);
        }
    }

    private void InvalidateWatches(IEnumerable<byte[]> keys)
    {
        foreach (var key in keys)
            InvalidateWatch(key);
    }

    private void InvalidateWatch(byte[] key)
    {
        if (watches.TryGetValue(key, out var listeners))
        {
            foreach (var session in listeners)
                session.WatchInvalidated = true;
        }
    }

    private RespReply Authorize(ClientSession session, byte[][] args)
    {
        if (args.Length is not (2 or 3))
            return WrongArgumentCount();
        if (passwordHash is null)
            return Error("no password is configured");
        if ((args.Length == 3 && !args[1].AsSpan().SequenceEqual("default"u8))
            || !CryptographicOperations.FixedTimeEquals(passwordHash, SHA256.HashData(args[^1])))
            return new RespReply.Error("WRONGPASS invalid username-password pair");
        session.Authenticated = true;
        return new RespReply.Simple("OK");
    }

    private static bool MayGrow(string name) => name is "SET" or "INCR" or "DECR" or "LPUSH" or "RPUSH" or "HSET" or "SADD" or "ZADD";

    private static bool IsWrite(string name) => MayGrow(name) || name is "DEL" or "EXPIRE" or "PEXPIRE" or "PERSIST"
        or "LPOP" or "RPOP" or "HDEL" or "SREM" or "ZREM";

    private static RespReply.Error ReadOnly() => new("READONLY You can't write against a read only replica.");

    private static bool? ValidArity(string name, int count) => name switch
    {
        "UNWATCH" => count == 1,
        "PING" => count is 1 or 2,
        "ECHO" or "GET" or "INCR" or "DECR" or "TYPE" or "KEYS" or "TTL" or "PTTL" or "PERSIST"
            or "LPOP" or "RPOP" or "HGETALL" or "SMEMBERS" or "ZCARD" => count == 2,
        "DEL" or "EXISTS" => count >= 2,
        "SET" or "LPUSH" or "RPUSH" or "HDEL" or "SADD" or "SREM" or "ZREM" => count >= 3,
        "EXPIRE" or "PEXPIRE" or "HGET" or "SISMEMBER" or "ZSCORE" or "ZRANK" or "PUBLISH" => count == 3,
        "LRANGE" => count == 4,
        "HSET" or "ZADD" => count >= 4 && count % 2 == 0,
        "ZRANGE" => count is 4 or 5,
        "ZQUERY" => count == 6,
        _ => null
    };
}
