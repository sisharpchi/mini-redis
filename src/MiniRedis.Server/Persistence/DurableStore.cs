using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MiniRedis.Server.Persistence;

internal enum FlushPolicy
{
    Always,
    EverySecond,
    No
}

internal sealed class DurableStore : IDisposable
{
    private const int HashOffset = 3 * sizeof(int);
    private const int HeaderSize = HashOffset + SHA256.HashSizeInBytes;
    private readonly FileStream journal;
    private readonly string snapshot;
    private readonly FlushPolicy policy;
    private bool pending;
    private long lastFlush = Environment.TickCount64;

    public DurableStore(string directory, FlushPolicy policy)
    {
        Directory.CreateDirectory(directory);
        snapshot = Path.Combine(directory, "snapshot.mr");
        journal = new FileStream(Path.Combine(directory, "append.aof"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.Read);
        this.policy = policy;
    }

    public long Load(Action<StateRecord> apply)
    {
        long offset = 0;
        if (File.Exists(snapshot))
        {
            using var input = File.OpenRead(snapshot);
            var record = Read(input, allowIncompleteTail: false);
            if (record is null || !record.Snapshot || input.Position != input.Length)
                throw new InvalidDataException("The snapshot must contain one complete snapshot record.");
            apply(record);
            offset = record.Offset;
        }

        var snapshotOffset = offset;
        journal.Position = 0;
        while (journal.Position < journal.Length)
        {
            var start = journal.Position;
            var record = Read(journal, allowIncompleteTail: true);
            if (record is null)
            {
                journal.SetLength(start);
                journal.Position = start;
                journal.Flush(flushToDisk: true);
                break;
            }
            if (record.Snapshot || record.Offset == 0)
                throw new InvalidDataException("Only mutations are allowed in the AOF.");
            if (record.Offset <= snapshotOffset)
                continue;
            if (record.Offset != offset + 1)
                throw new InvalidDataException("The AOF mutation sequence has a gap or duplicate.");
            apply(record);
            offset = record.Offset;
        }
        return offset;
    }

    public void Append(byte[] bytes)
    {
        Write(journal, bytes);
        pending = true;
        if (policy == FlushPolicy.Always)
            Flush();
        else if (policy == FlushPolicy.No)
            journal.Flush(flushToDisk: false);
    }

    public void FlushDue()
    {
        if (policy == FlushPolicy.EverySecond && pending && Environment.TickCount64 - lastFlush >= 1000)
            Flush();
    }

    public void Save(byte[] bytes)
    {
        var temporary = snapshot + ".tmp";
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Write(output, bytes);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, snapshot, overwrite: true);
        // Replay skips log records already covered if a restart interrupts compaction here.
        journal.SetLength(0);
        journal.Position = 0;
        Flush();
    }

    public void Dispose()
    {
        try
        {
            if (pending)
                Flush();
        }
        finally
        {
            journal.Dispose();
        }
    }

    private void Flush()
    {
        journal.Flush(flushToDisk: true);
        pending = false;
        lastFlush = Environment.TickCount64;
    }

    private static void Write(Stream output, byte[] payload)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        "MRD1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], ~payload.Length);
        SHA256.HashData(payload, header[HashOffset..]);
        output.Write(header);
        output.Write(payload);
    }

    private static StateRecord? Read(Stream input, bool allowIncompleteTail)
    {
        var remaining = input.Length - input.Position;
        if (remaining < HeaderSize)
            return Incomplete(allowIncompleteTail);

        Span<byte> header = stackalloc byte[HeaderSize];
        input.ReadExactly(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (!header[..4].SequenceEqual("MRD1"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != ~length
            || length <= 0 || length > StateCodec.MaximumRecordBytes)
            throw new InvalidDataException("Invalid state record length.");
        if (remaining - HeaderSize < length)
            return Incomplete(allowIncompleteTail);

        var payload = new byte[length];
        input.ReadExactly(payload);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, hash);
        if (!hash.SequenceEqual(header[HashOffset..]))
            throw new InvalidDataException("State record checksum mismatch.");
        return StateCodec.Decode(payload);
    }

    private static StateRecord? Incomplete(bool allowIncompleteTail) =>
        allowIncompleteTail ? null : throw new InvalidDataException("Truncated snapshot.");
}
