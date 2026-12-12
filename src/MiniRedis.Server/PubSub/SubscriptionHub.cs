using MiniRedis.Protocol;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.PubSub;

// The command lock protects both indexes and preserves the order of acknowledgements and messages.
internal sealed class SubscriptionHub
{
    private readonly Dictionary<byte[], HashSet<ClientSession>> channels = new(BinaryKeyComparer.Instance);

    public RespReply? Subscribe(ClientSession client, byte[][] arguments)
    {
        if (client.Subscriptions.Count + arguments.Length - 1 > 64)
            return new RespReply.Error("ERR subscription count exceeds the limit");

        foreach (var name in arguments.AsSpan(1))
        {
            if (!channels.TryGetValue(name, out var subscribers))
            {
                subscribers = new HashSet<ClientSession>();
                channels.Add(name, subscribers);
            }
            subscribers.Add(client);
            client.Subscriptions.Add(name);
            if (!client.SendPush(Acknowledgement("subscribe"u8.ToArray(), name, client)))
                break;
        }
        return null;
    }

    public RespReply? Unsubscribe(ClientSession client, byte[][] arguments)
    {
        var names = arguments.Length > 1 ? arguments[1..] : client.Subscriptions.ToArray();
        if (names.Length == 0)
            client.SendPush(Acknowledgement("unsubscribe"u8.ToArray(), null, client));
        foreach (var name in names)
        {
            Remove(client, name);
            if (!client.SendPush(Acknowledgement("unsubscribe"u8.ToArray(), name, client)))
                break;
        }
        return null;
    }

    public int Publish(byte[] channel, byte[] data)
    {
        if (!channels.TryGetValue(channel, out var subscribers))
            return 0;
        var message = new RespReply.Array([
            new RespReply.Bulk("message"u8.ToArray()), new RespReply.Bulk(channel), new RespReply.Bulk(data)
        ]);
        var delivered = 0;
        foreach (var client in subscribers)
        {
            if (client.SendPush(message))
                delivered++;
        }
        return delivered;
    }

    public void Disconnect(ClientSession client)
    {
        foreach (var name in client.Subscriptions.ToArray())
            Remove(client, name);
    }

    private void Remove(ClientSession client, byte[] name)
    {
        if (!client.Subscriptions.Remove(name))
            return;
        var subscribers = channels[name];
        subscribers.Remove(client);
        if (subscribers.Count == 0)
            channels.Remove(name);
    }

    private static RespReply.Array Acknowledgement(byte[] command, byte[]? name, ClientSession client) =>
        new([new RespReply.Bulk(command), new RespReply.Bulk(name), new RespReply.Integer(client.Subscriptions.Count)]);
}
