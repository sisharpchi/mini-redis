using MiniRedis.Protocol;
using MiniRedis.Server.Configuration;
using MiniRedis.Server.Persistence;
using MiniRedis.Server.Replication;
using MiniRedis.Server.Storage;
using MiniRedis.Server.Networking;
using System.Text;

namespace MiniRedis.Server.Commands;

internal sealed partial class CommandProcessor
{
    private readonly DurableStore? durability;
    private readonly MemoryOptions memory;
    private readonly ReplicationFeed? replication;
    private readonly bool replica;
    private Exception? storageFailure;
    private long offset;
    private long lastReplicationContact;
    private string? primaryEpoch;

    public event Action<Exception>? StorageFaulted;

    private long UnixNow() => clock.GetUtcNow().ToUnixTimeMilliseconds();

    private void Commit(byte[][] keys)
    {
        if (keys.Length == 0)
            return;
        InvalidateWatches(keys);
        if (replica || (durability is null && replication is null))
            return;
        try
        {
            var now = Now();
            var unix = UnixNow();
            var changes = keys.Select(key => new KeyChange(key, keyspace.GetStored(key) is { } entry
                ? SavedValue.From(entry, now, unix) : null)).ToArray();
            var bytes = StateCodec.Encode(new StateRecord(StateRecord.CurrentVersion, offset + 1, false, changes));
            durability?.Append(bytes);
            replication?.Publish(offset + 1, bytes);
            offset++;
        }
        catch (IOException error)
        {
            FaultStorage(error);
            throw;
        }
    }

    private byte[] CreateSnapshot()
    {
        var now = Now();
        var unix = UnixNow();
        var entries = keyspace.Entries.Where(entry => !entry.IsExpired(now))
            .Select(entry => new KeyChange(entry.Key, SavedValue.From(entry, now, unix))).ToArray();
        return StateCodec.Encode(new StateRecord(StateRecord.CurrentVersion, offset, true, entries));
    }

    private RespReply Save()
    {
        if (durability is null)
            return Error("persistence is disabled");
        byte[] snapshot;
        try
        {
            snapshot = CreateSnapshot();
        }
        catch (IOException error)
        {
            return Error(error.Message);
        }
        try
        {
            durability.Save(snapshot);
            return new RespReply.Simple("OK");
        }
        catch (IOException error)
        {
            FaultStorage(error);
            throw;
        }
    }

    private void ApplyState(StateRecord record)
    {
        var now = Now();
        var unix = UnixNow();
        var replacements = new List<(byte[] Key, RedisEntry? Entry, long? Deadline)>();
        var seen = new HashSet<byte[]>(BinaryKeyComparer.Instance);
        foreach (var change in record.Changes)
        {
            if (!seen.Add(change.Key))
                throw new InvalidDataException("Duplicate key in the state record.");
            var value = change.Value;
            var entry = value?.Create(change.Key);
            if (entry is not null && !MemoryOptions.EntryFits(entry))
                throw new InvalidDataException("Stored entry exceeds the key size limit.");
            replacements.Add((change.Key, entry, value?.Deadline));
        }

        if (record.Snapshot)
        {
            foreach (var entry in keyspace.Entries.ToArray())
                keyspace.Delete(entry);
        }
        foreach (var (key, entry, deadline) in replacements)
        {
            if (keyspace.GetStored(key) is { } old)
                keyspace.Delete(old);
            if (entry is null || (deadline.HasValue && deadline.Value <= unix))
                continue;
            keyspace.Add(entry);
            if (deadline.HasValue)
                keyspace.SetExpiration(entry, SavedValue.AddTime(now, deadline.Value - unix));
        }
    }

    public (string Epoch, long Offset) ReplicaPosition
    {
        get
        {
            lock (gate)
                return (primaryEpoch ?? "-", offset);
        }
    }

    public void ApplyReplication(string epoch, long nextOffset, byte[]? bytes)
    {
        lock (gate)
        {
            CheckStorage();
            if (!replica)
                throw new InvalidOperationException("The server is not a replica.");
            if (bytes is null)
            {
                if (epoch != primaryEpoch || nextOffset != offset)
                    throw new InvalidDataException("Primary offset differs from the replica offset.");
            }
            else
            {
                var record = StateCodec.Decode(bytes);
                if (record.Offset != nextOffset || (!record.Snapshot && (primaryEpoch != epoch || offset + 1 != nextOffset)))
                    throw new InvalidDataException("The replication stream has a gap.");
                ApplyState(record);
                try
                {
                    if (record.Snapshot)
                        durability?.Save(bytes);
                    else
                        durability?.Append(bytes);
                }
                catch (IOException error)
                {
                    FaultStorage(error);
                    throw;
                }
                InvalidateWatches(keyspace.TakeChanges());
                offset = nextOffset;
                primaryEpoch = epoch;
            }
            lastReplicationContact = Environment.TickCount64;
        }
    }

    private RespReply Sync(ClientSession session, byte[][] arguments)
    {
        if (replication is null)
            return Error("primary replication is disabled");
        var epoch = Encoding.ASCII.GetString(arguments[1]);
        if (!TryInteger(arguments[2], out var acknowledged) || acknowledged < 0)
            return Error("invalid replication offset");
        session.AcknowledgedOffset = epoch == replication.Epoch && acknowledged <= offset ? acknowledged : null;
        return replication.Pull(epoch, acknowledged, offset, CreateSnapshot);
    }

    private RespReply Info()
    {
        var connected = sessions.Where(session => session.AcknowledgedOffset.HasValue).ToArray();
        var maximumLag = connected.Length > 0 ? connected.Max(session => offset - session.AcknowledgedOffset.GetValueOrDefault()) : 0;
        var upstream = lastReplicationContact > 0 && Environment.TickCount64 - lastReplicationContact < 5000 ? "up" : "down";
        var text = $"# MiniRedis\r\nrole:{(replica ? "slave" : "master")}\r\nconnected_slaves:{connected.Length}\r\n"
            + $"replication_offset:{offset}\r\nmaster_link_status:{upstream}\r\nreplica_max_lag:{maximumLag}\r\n"
            + $"used_memory_estimate:{keyspace.Entries.Sum(MemoryOptions.Estimate)}\r\nmaxmemory:{memory.MaxBytes}\r\n";
        return new RespReply.Bulk(Encoding.ASCII.GetBytes(text));
    }

    private RespReply ReadConfig(byte[][] arguments)
    {
        if (arguments.Length != 3 || CommandName(arguments[1]) != "GET")
            return Error("only CONFIG GET save or appendonly is supported");
        return CommandName(arguments[2]) switch
        {
            "SAVE" => new RespReply.Array([new RespReply.Bulk("save"u8.ToArray()), new RespReply.Bulk([])]),
            "APPENDONLY" => new RespReply.Array([new RespReply.Bulk("appendonly"u8.ToArray()),
                new RespReply.Bulk(durability is null ? "no"u8.ToArray() : "yes"u8.ToArray())]),
            _ => new RespReply.Array([])
        };
    }

    private void CheckStorage()
    {
        if (storageFailure is not null)
            throw new IOException("Storage is unavailable.", storageFailure);
    }

    private void FaultStorage(Exception error)
    {
        storageFailure = error;
        StorageFaulted?.Invoke(error);
    }
}
