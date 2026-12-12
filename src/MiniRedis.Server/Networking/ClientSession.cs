using System.Threading.Channels;
using MiniRedis.Protocol;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Networking;

internal sealed class ClientSession(Action abort)
{
    public Channel<RespReply> Outgoing { get; } = Channel.CreateBounded<RespReply>(new BoundedChannelOptions(64)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });

    public HashSet<byte[]> Subscriptions { get; } = new(BinaryKeyComparer.Instance);
    public HashSet<byte[]> WatchedKeys { get; } = new(BinaryKeyComparer.Instance);
    public List<byte[][]>? Transaction { get; set; }
    public int TransactionBytes { get; set; }
    public bool TransactionError { get; set; }
    public bool WatchInvalidated { get; set; }
    public bool Authenticated { get; set; }
    public long? AcknowledgedOffset { get; set; }

    public bool SendPush(RespReply reply)
    {
        if (Outgoing.Writer.TryWrite(reply))
            return true;
        abort();
        return false;
    }
}
