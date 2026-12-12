using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Storage;
using Xunit;

namespace MiniRedis.UnitTests;

public sealed class CoreTests
{
    [Fact]
    public void Conditional_set_uses_the_live_key_and_preserves_a_failed_writes_deadline()
    {
        var clock = new ManualClock();
        var commands = new CommandProcessor(clock);
        RespReply Run(params string[] words) => commands.Execute(Words(words));

        Assert.IsType<RespReply.Bulk>(Run("SET", "key", "first", "XX"));
        Assert.Equal("OK", Assert.IsType<RespReply.Simple>(Run("SET", "key", "first", "PX", "20", "NX")).Value);
        Assert.Null(Assert.IsType<RespReply.Bulk>(Run("SET", "key", "second", "NX")).Value);
        Assert.Equal(20, Assert.IsType<RespReply.Integer>(Run("PTTL", "key")).Value);
        Assert.IsType<RespReply.Error>(Run("SET", "key", "second", "NX", "XX"));
        clock.Advance(20);
        Assert.Equal("OK", Assert.IsType<RespReply.Simple>(Run("SET", "key", "after", "NX")).Value);
        Assert.Equal("OK", Assert.IsType<RespReply.Simple>(Run("SET", "key", "changed", "XX")).Value);
        Assert.Equal(-1, Assert.IsType<RespReply.Integer>(Run("PTTL", "key")).Value);
    }

    [Fact]
    public void Commands_return_the_expected_reply_types()
    {
        var commands = new CommandProcessor(new ManualClock());
        RespReply Run(params string[] words) => commands.Execute(Words(words));

        Assert.True(Run("pInG") is RespReply.Simple("PONG"), "Command names are case-insensitive");
        Assert.True(Run("PING", "message") is RespReply.Bulk { Value: { } message } && Text(message) == "message", "PING returns an optional message");
        Assert.True(Run("ECHO", "") is RespReply.Bulk { Value.Length: 0 }, "ECHO preserves an empty string");
        Assert.True(Run("ECHO") is RespReply.Error("ERR wrong number of arguments"), "Known command with the wrong arity");
        Assert.True(Run("NOPE") is RespReply.Error("ERR unknown command"), "Unknown command");

        Assert.True(Run("SET", "key", "0") is RespReply.Simple("OK"), "SET string");
        Assert.True(Run("TYPE", "key") is RespReply.Simple("string"), "TYPE for a string");
        Assert.True(Run("EXISTS", "key", "absent", "key") is RespReply.Integer(2), "EXISTS counts repeated arguments");
        Assert.True(BulkItems(Run("KEYS", "*")).SequenceEqual(["key"]), "KEYS returns the live key");
        Assert.True(Run("KEYS", "k*") is RespReply.Error, "KEYS accepts the literal wildcard only");
        Assert.True(Run("DEL", "key", "key") is RespReply.Integer(1), "DEL deletes a repeated key once");
        Assert.True(Run("TYPE", "key") is RespReply.Simple("none"), "TYPE for an absent key");

        Run("SET", "overflow", long.MaxValue.ToString());
        Assert.True(Run("INCR", "overflow") is RespReply.Error, "INCR rejects overflow");
        Assert.True(Run("GET", "overflow") is RespReply.Bulk { Value: { } maximum } && Text(maximum) == long.MaxValue.ToString(),
            "Rejected increment preserves the old value");
        Assert.True(Run("EXPIRE", "overflow", "0") is RespReply.Integer(1), "Zero expiry deletes a key immediately");
        Assert.True(Run("EXPIRE", "overflow", "10") is RespReply.Integer(0), "EXPIRE reports a missing key");

        Assert.True(Run("ZADD", "set", "2", "alan", "2", "ada") is RespReply.Integer(2), "ZADD counts new members");
        Assert.True(Run("TYPE", "set") is RespReply.Simple("zset"), "TYPE for a sorted set");
        Assert.True(Run("GET", "set") is RespReply.Error { Message: var error } && error.StartsWith("WRONGTYPE", StringComparison.Ordinal),
            "GET reports the sorted set's wrong type");
        Assert.True(Run("ZSCORE", "set", "alan") is RespReply.Bulk { Value: { } score } && Text(score) == "2", "ZSCORE returns a bulk string");
        Assert.True(Run("ZRANK", "set", "ada") is RespReply.Integer(0), "ZRANK breaks ties by name");
        Assert.True(BulkItems(Run("ZRANGE", "set", "-2", "-1", "WITHSCORES")).SequenceEqual(["ada", "2", "alan", "2"]), "ZRANGE includes both endpoints");
        Assert.True(Run("ZREM", "set", "alan", "ada") is RespReply.Integer(2), "ZREM removes both members");
        Assert.True(Run("ZCARD", "set") is RespReply.Integer(0) && Run("TYPE", "set") is RespReply.Simple("none"), "Removing all members deletes the key");
    }

    [Fact]
    public async Task Resp_encodes_exact_frames_and_preserves_binary_data()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var frame = new MemoryStream();
        var writer = new RespWriter(frame);
        await writer.WriteCommandAsync(Words("SET", "name", "Ada"), token);
        Assert.True(frame.ToArray().AsSpan().SequenceEqual("*3\r\n$3\r\nSET\r\n$4\r\nname\r\n$3\r\nAda\r\n"u8),
            "SET must match the documented RESP frame");

        frame.SetLength(0);
        await writer.WriteReplyAsync(new RespReply.Array([new RespReply.Bulk(null), new RespReply.Bulk([])]), token);
        Assert.True(frame.ToArray().AsSpan().SequenceEqual("*2\r\n$-1\r\n$0\r\n\r\n"u8),
            "Missing and empty strings must have distinct encodings");

        frame.SetLength(0);
        var binary = new byte[48 * 1024];
        new Random(42).NextBytes(binary);
        await writer.WriteReplyAsync(new RespReply.Array([new RespReply.Bulk(binary), new RespReply.Integer(42)]), token);
        frame.Position = 0;
        var reply = await new RespReader(frame).ReadReplyAsync(token);
        Assert.True(reply is RespReply.Array { Items: [RespReply.Bulk { Value: { } bytes }, RespReply.Integer(42)] }
            && bytes.AsSpan().SequenceEqual(binary), "The output buffer must preserve a large binary payload and its following reply");
    }

    [Fact]
    public void Hash_table_preserves_collisions_and_rehashes_without_duplicates()
    {
        var table = new HashTable<string>();
        // Keys in the same initial bucket force the linked-chain path.
        var collidingKeys = Enumerable.Range(0, 64)
            .Select(value => BitConverter.GetBytes(value))
            .GroupBy(key => BinaryKeyComparer.Instance.GetHashCode(key) & 7)
            .First(group => group.Count() >= 5)
            .Take(5).ToArray();
        foreach (var key in collidingKeys)
            table.Add(key, Convert.ToHexString(key));
        Assert.True(table.Remove(collidingKeys[2]), "Remove a key inside a collision chain");
        Assert.True(table.Get(collidingKeys[0].ToArray()) == Convert.ToHexString(collidingKeys[0]), "Find a key using a different byte array");
        Assert.True(table.Get(collidingKeys[2]) is null, "The removed key should be absent");

        for (var value = 0; value < 600; value++)
            table.Add(Bytes($"key-{value}"), $"value-{value}");
        for (var value = 0; value < 600; value++)
        {
            var key = Bytes($"key-{value}");
            if (value % 3 == 0)
                Assert.True(table.Remove(key), $"Remove rehashed key {value}");
            else
                Assert.True(table.Get(key) == $"value-{value}", $"Find rehashed key {value}");
        }
        Assert.True(table.Values().Distinct().Count() == 404 && table.Values().Count() == 404,
            "Enumeration must visit both bucket arrays without duplicates");
    }

    [Fact]
    public void Sorted_set_matches_the_reference_order_after_mutations()
    {
        var set = new SortedMembers();
        var expected = new Dictionary<string, int>();
        var random = new Random(123456);
        for (var step = 0; step < 900; step++)
        {
            var name = $"member-{random.Next(120):D3}";
            if (random.Next(4) == 0)
            {
                Assert.True(set.Remove(Bytes(name)) == expected.Remove(name), "Removal should match the dictionary");
            }
            else
            {
                var score = random.Next(-35, 35);
                Assert.True(set.Add(new ScoredMember(Bytes(name), score)) == !expected.ContainsKey(name), "Tell a new member from a score update");
                expected[name] = score;
            }

            if (step % 29 != 0 || expected.Count == 0)
                continue;

            var ordered = expected.OrderBy(item => item.Value).ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
            var actual = set.Range(0, set.Count - 1).Select(item => (Text(item.Name), (int)item.Score));
            Assert.True(actual.SequenceEqual(ordered.Select(pair => (pair.Key, pair.Value))), "AVL order must match sorting by score and name");
            var start = random.Next(ordered.Length);
            var rank = set.LowerBoundRank(new ScoredMember(Bytes(ordered[start].Key), ordered[start].Value));
            Assert.True(rank == start, "Rank should account for left subtree sizes");
            var slice = set.Range(start, Math.Min(start + 3, ordered.Length - 1)).Select(item => Text(item.Name));
            Assert.True(slice.SequenceEqual(ordered.Skip(start).Take(4).Select(pair => pair.Key)), "Inclusive rank slice");
        }

        var commands = new CommandProcessor(TimeProvider.System);
        Assert.True(commands.Execute(Words("ZADD", "scores", "2", "z", "1", "x", "2", "a")) is RespReply.Integer(3), "Insert three members");
        var query = commands.Execute(Words("ZQUERY", "scores", "2", "a", "-1", "2"));
        Assert.True(BulkItems(query).SequenceEqual(["x", "1", "a", "2"]), "ZQUERY offsets from the first matching pair and limits the number of pairs");
        Assert.True(commands.Execute(Words("ZADD", "scores", "4", "new", "NaN", "bad")) is RespReply.Error, "Reject a bad score");
        Assert.True(commands.Execute(Words("ZCARD", "scores")) is RespReply.Integer(3), "Failed ZADD must leave members unchanged");
    }

    [Fact]
    public void Expiration_uses_the_same_clock_for_lookup_and_sweep()
    {
        var clock = new ManualClock();
        var commands = new CommandProcessor(clock);
        RespReply Run(params string[] words) => commands.Execute(Words(words));

        Assert.True(Run("TTL", "missing") is RespReply.Integer(-2), "TTL replies -2 for an absent key");
        Assert.True(Run("SET", "session", "1", "PX", "100") is RespReply.Simple("OK"), "Create an expiring key");
        Assert.True(Run("INCR", "session") is RespReply.Integer(2), "INCR updates the value");
        clock.Advance(30);
        Assert.True(Run("PTTL", "session") is RespReply.Integer(70), "INCR preserves the deadline");
        clock.Advance(70);
        Assert.True(Run("GET", "session") is RespReply.Bulk(null), "Exact deadline is treated as expired even without a sweep");

        Run("SET", "renew", "old", "PX", "50");
        Run("SET", "persist", "old", "PX", "50");
        Run("SET", "replace", "old", "PX", "50");
        Assert.True(Run("PEXPIRE", "renew", "500") is RespReply.Integer(1), "Replace an existing deadline");
        Assert.True(Run("PERSIST", "persist") is RespReply.Integer(1), "Remove the deadline");
        Run("SET", "replace", "new");
        clock.Advance(100);
        commands.SweepExpired();
        Assert.True(Run("PTTL", "renew") is RespReply.Integer(400), "An old deadline cannot remove the renewed entry");
        Assert.True(Run("TTL", "persist") is RespReply.Integer(-1), "Persistent key has no deadline");
        Assert.True(Run("GET", "replace") is RespReply.Bulk { Value: { } value } && Text(value) == "new", "A replacement has no old deadline");

        var keyspace = new Keyspace();
        var expired = new StringEntry(Bytes("idle"), Bytes("value"));
        keyspace.Add(expired);
        keyspace.SetExpiration(expired, 10);
        keyspace.SweepExpired(10);
        Assert.True(!expired.HasExpiration && keyspace.Find(expired.Key, 0) is null, "Sweep removes an untouched key from both heap and table");
    }

    private static IEnumerable<string> BulkItems(RespReply reply)
    {
        if (reply is not RespReply.Array array)
            throw new InvalidOperationException("Expected an array reply");
        foreach (var item in array.Items)
        {
            if (item is not RespReply.Bulk { Value: { } value })
                throw new InvalidOperationException("Expected a bulk string inside the array");
            yield return Text(value);
        }
    }

    private static byte[][] Words(params string[] words) => Array.ConvertAll(words, Bytes);
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private sealed class ManualClock : TimeProvider
    {
        private long milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public void Advance(long amount) => milliseconds += amount;
    }
}
