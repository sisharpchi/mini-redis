using System.Text;
using MiniRedis.Protocol;

namespace MiniRedis.Server.Replication;

// The engine lock orders updates with state snapshots and reads of the backlog.
internal sealed class ReplicationFeed(int maximumBacklogBytes = 32 * 1024 * 1024)
{
    private readonly Queue<long> order = new();
    private readonly Dictionary<long, byte[]> backlog = new();
    private long bytes;

    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public void Publish(long offset, byte[] record)
    {
        order.Enqueue(offset);
        backlog.Add(offset, record);
        bytes += record.Length;
        while (bytes > maximumBacklogBytes || order.Count > 4096)
        {
            var first = order.Dequeue();
            bytes -= backlog[first].Length;
            backlog.Remove(first);
        }
    }

    public RespReply Pull(string epoch, long requested, long current, Func<byte[]> snapshot)
    {
        if (epoch == Epoch && requested == current)
            return Message(current, null);
        if (epoch == Epoch && requested < current && backlog.TryGetValue(requested + 1, out var next))
            return Message(requested + 1, next);
        return Message(current, snapshot());
    }

    private RespReply Message(long offset, byte[]? data) => new RespReply.Array([
        new RespReply.Bulk(Encoding.ASCII.GetBytes(Epoch)), new RespReply.Integer(offset), new RespReply.Bulk(data)
    ]);
}
