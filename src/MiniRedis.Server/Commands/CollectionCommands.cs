using MiniRedis.Protocol;
using MiniRedis.Server.Storage;

namespace MiniRedis.Server.Commands;

internal sealed class CollectionCommands(Keyspace keyspace)
{
    public RespReply Push(byte[][] args, long now, bool left)
    {
        var entry = keyspace.Find(args[1], now);
        if (entry is null)
        {
            entry = new ListEntry(args[1]);
            keyspace.Add(entry);
        }
        if (entry is not ListEntry list)
            return CommandProcessor.WrongType();

        foreach (var item in args.AsSpan(2))
        {
            if (left)
                list.Items.AddFirst(item);
            else
                list.Items.AddLast(item);
        }
        keyspace.Changed(list);
        return new RespReply.Integer(list.Items.Count);
    }

    public RespReply Pop(byte[] key, long now, bool left)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Bulk(null);
        if (entry is not ListEntry list)
            return CommandProcessor.WrongType();

        var node = left ? list.Items.First : list.Items.Last;
        if (node is null)
            return new RespReply.Bulk(null);
        list.Items.Remove(node);
        if (list.Items.Count == 0)
            keyspace.Delete(list);
        else
            keyspace.Changed(list);
        return new RespReply.Bulk(node.Value);
    }

    public RespReply ListRange(byte[] key, long now, long start, long stop)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Array([]);
        if (entry is not ListEntry list)
            return CommandProcessor.WrongType();
        var range = IndexRange.FromRedis(start, stop, list.Items.Count);
        if (range is not { } indices)
            return new RespReply.Array([]);

        var items = new List<RespReply>();
        var index = 0;
        for (var node = list.Items.First; node is not null && index <= indices.Stop; node = node.Next, index++)
        {
            if (index >= indices.Start)
                items.Add(new RespReply.Bulk(node.Value));
        }
        return new RespReply.Array(items);
    }

    public RespReply SetFields(byte[][] args, long now)
    {
        var entry = keyspace.Find(args[1], now);
        if (entry is null)
        {
            entry = new HashEntry(args[1]);
            keyspace.Add(entry);
        }
        if (entry is not HashEntry hash)
            return CommandProcessor.WrongType();

        var before = hash.Fields.Count;
        for (var i = 2; i < args.Length; i += 2)
            hash.Fields[args[i]] = args[i + 1];
        keyspace.Changed(hash);
        return new RespReply.Integer(hash.Fields.Count - before);
    }

    public RespReply GetField(byte[] key, byte[] field, long now)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Bulk(null);
        if (entry is not HashEntry hash)
            return CommandProcessor.WrongType();
        hash.Fields.TryGetValue(field, out var value);
        return new RespReply.Bulk(value);
    }

    public RespReply DeleteFields(byte[][] args, long now)
    {
        var entry = keyspace.Find(args[1], now);
        if (entry is null)
            return new RespReply.Integer(0);
        if (entry is not HashEntry hash)
            return CommandProcessor.WrongType();

        var before = hash.Fields.Count;
        foreach (var field in args.AsSpan(2))
            hash.Fields.Remove(field);
        if (hash.Fields.Count == 0)
            keyspace.Delete(hash);
        else if (hash.Fields.Count != before)
            keyspace.Changed(hash);
        return new RespReply.Integer(before - hash.Fields.Count);
    }

    public RespReply GetFields(byte[] key, long now)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Array([]);
        if (entry is not HashEntry hash)
            return CommandProcessor.WrongType();

        var fields = new List<RespReply>();
        foreach (var (field, value) in hash.Fields)
        {
            fields.Add(new RespReply.Bulk(field));
            fields.Add(new RespReply.Bulk(value));
        }
        return new RespReply.Array(fields);
    }

    public RespReply AddSetMembers(byte[][] args, long now)
    {
        var entry = keyspace.Find(args[1], now);
        if (entry is null)
        {
            entry = new SetEntry(args[1]);
            keyspace.Add(entry);
        }
        if (entry is not SetEntry set)
            return CommandProcessor.WrongType();

        var before = set.Members.Count;
        foreach (var member in args.AsSpan(2))
            set.Members.Add(member);
        if (set.Members.Count != before)
            keyspace.Changed(set);
        return new RespReply.Integer(set.Members.Count - before);
    }

    public RespReply RemoveSetMembers(byte[][] args, long now)
    {
        var entry = keyspace.Find(args[1], now);
        if (entry is null)
            return new RespReply.Integer(0);
        if (entry is not SetEntry set)
            return CommandProcessor.WrongType();

        var before = set.Members.Count;
        foreach (var member in args.AsSpan(2))
            set.Members.Remove(member);
        if (set.Members.Count == 0)
            keyspace.Delete(set);
        else if (set.Members.Count != before)
            keyspace.Changed(set);
        return new RespReply.Integer(before - set.Members.Count);
    }

    public RespReply GetSetMembers(byte[] key, long now)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Array([]);
        if (entry is not SetEntry set)
            return CommandProcessor.WrongType();

        var members = new List<RespReply>();
        foreach (var member in set.Members)
            members.Add(new RespReply.Bulk(member));
        return new RespReply.Array(members);
    }

    public RespReply HasSetMember(byte[] key, byte[] member, long now)
    {
        var entry = keyspace.Find(key, now);
        if (entry is null)
            return new RespReply.Integer(0);
        if (entry is not SetEntry set)
            return CommandProcessor.WrongType();
        return new RespReply.Integer(set.Members.Contains(member) ? 1 : 0);
    }
}
