using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Configuration;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Persistence;
using MiniRedis.Server.Replication;
using Xunit;

namespace MiniRedis.UnitTests;

public sealed class EngineTests
{
    [Fact]
    public void Transactions_detect_watch_conflicts_and_keep_runtime_errors_in_the_reply()
    {
        var engine = new CommandProcessor(TimeProvider.System);
        var session = new ClientSession(() => { });
        engine.Connect(session);

        Ok(Call(engine, session, "WATCH", "missing"));
        Ok(Call(engine, session, "MULTI"));
        Assert.Equal("QUEUED", Simple(Call(engine, session, "SET", "result", "bad")));
        Ok(Run(engine, "SET", "missing", "exists"));
        Assert.Equal(1, Integer(Run(engine, "DEL", "missing")));
        Assert.IsType<RespReply.NullArray>(Call(engine, session, "EXEC"));
        Assert.Null(Bulk(Run(engine, "GET", "result")));

        Ok(Call(engine, session, "MULTI"));
        Assert.IsType<RespReply.Error>(Call(engine, session, "SET"));
        Assert.StartsWith("EXECABORT", Assert.IsType<RespReply.Error>(Call(engine, session, "EXEC")).Message);

        Ok(Call(engine, session, "MULTI"));
        Assert.Equal("QUEUED", Simple(Call(engine, session, "SET", "result", "text")));
        Assert.Equal("QUEUED", Simple(Call(engine, session, "DECR", "result")));
        Assert.Equal("QUEUED", Simple(Call(engine, session, "DECR", "counter")));
        var results = Assert.IsType<RespReply.Array>(Call(engine, session, "EXEC")).Items;
        Ok(results[0]);
        Assert.IsType<RespReply.Error>(results[1]);
        Assert.Equal(-1, Integer(results[2]));
        Assert.Equal("text", Bulk(Run(engine, "GET", "result")));
        Assert.Equal("-1", Bulk(Run(engine, "GET", "counter")));

        Ok(Call(engine, session, "WATCH", "result"));
        Ok(Call(engine, session, "UNWATCH"));
        Ok(Run(engine, "SET", "result", long.MinValue.ToString()));
        Assert.IsType<RespReply.Error>(Run(engine, "DECR", "result"));
        Ok(Call(engine, session, "MULTI"));
        Call(engine, session, "DEL", "result");
        Ok(Call(engine, session, "DISCARD"));
        Assert.NotNull(Bulk(Run(engine, "GET", "result")));
        engine.Disconnect(session);
    }

    [Fact]
    public void Watch_observes_expiration_even_before_the_background_sweep()
    {
        var clock = new TestClock();
        var engine = new CommandProcessor(clock);
        var session = new ClientSession(() => { });
        Ok(Run(engine, "SET", "timer", "on", "PX", "100"));
        Ok(Call(engine, session, "WATCH", "timer"));
        Ok(Call(engine, session, "MULTI"));
        Call(engine, session, "SET", "result", "bad");
        clock.Milliseconds += 100;
        Assert.IsType<RespReply.NullArray>(Call(engine, session, "EXEC"));
    }

    [Fact]
    public void Snapshot_and_aof_replay_binary_values_transactions_and_absolute_deadlines()
    {
        using var directory = new ScratchDirectory();
        var clock = new TestClock();
        using (var disk = new DurableStore(directory.Path, FlushPolicy.Always))
        {
            var engine = new CommandProcessor(clock, disk);
            Ok(Run(engine, "SET", "deadline", "short-lived", "PX", "1000"));
            Ok(engine.Execute(["SET"u8.ToArray(), [0, 255], [13, 10, 0, 255]]));
            Run(engine, "RPUSH", "list", "one", "two");
            Run(engine, "HSET", "hash", "name", "Ada");
            Run(engine, "SADD", "set", "tcp");
            Run(engine, "ZADD", "zset", "inf", "high");
            Ok(Run(engine, "SAVE"));
            Assert.Equal(0, new FileInfo(System.IO.Path.Combine(directory.Path, "append.aof")).Length);
            var session = new ClientSession(() => { });
            Ok(Call(engine, session, "MULTI"));
            Call(engine, session, "SET", "written", "after snapshot");
            Call(engine, session, "DECR", "counter");
            Assert.IsType<RespReply.Array>(Call(engine, session, "EXEC"));
        }

        clock.Milliseconds += 600;
        var journal = System.IO.Path.Combine(directory.Path, "append.aof");
        var intact = new FileInfo(journal).Length;
        using (var truncated = new FileStream(journal, FileMode.Append))
            truncated.Write([1, 2, 3]);
        using (var disk = new DurableStore(directory.Path, FlushPolicy.Always))
        {
            var recovered = new CommandProcessor(clock, disk);
            Assert.Equal(intact, new FileInfo(journal).Length);
            Assert.Equal(400, Integer(Run(recovered, "PTTL", "deadline")));
            Assert.Equal(new byte[] { 13, 10, 0, 255 },
                Assert.IsType<RespReply.Bulk>(recovered.Execute(["GET"u8.ToArray(), [0, 255]])).Value);
            Assert.Equal("after snapshot", Bulk(Run(recovered, "GET", "written")));
            Assert.Equal("-1", Bulk(Run(recovered, "GET", "counter")));
            Assert.Equal("Ada", Bulk(Run(recovered, "HGET", "hash", "name")));
            Assert.Equal(1, Integer(Run(recovered, "SISMEMBER", "set", "tcp")));
            Assert.Equal("inf", Bulk(Run(recovered, "ZSCORE", "zset", "high")));
            Assert.Equal("one", Bulk(Run(recovered, "LPOP", "list")));
        }

        clock.Milliseconds += 400;
        using var finalDisk = new DurableStore(directory.Path, FlushPolicy.No);
        var final = new CommandProcessor(clock, finalDisk);
        Assert.Null(Bulk(Run(final, "GET", "deadline")));
        Assert.Equal("two", Bulk(Run(final, "LPOP", "list")));
    }

    [Fact]
    public void Aof_rejects_corruption_in_a_complete_record()
    {
        using var directory = new ScratchDirectory();
        using (var disk = new DurableStore(directory.Path, FlushPolicy.Always))
            Ok(Run(new CommandProcessor(TimeProvider.System, disk), "SET", "key", "value"));
        var path = System.IO.Path.Combine(directory.Path, "append.aof");
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 1;
            file.WriteByte(0x7f);
        }
        using var reopened = new DurableStore(directory.Path, FlushPolicy.Always);
        Assert.Throws<InvalidDataException>(() => new CommandProcessor(TimeProvider.System, reopened));
    }

    [Fact]
    public void Rejected_growth_preserves_value_and_expiry_and_does_not_evict_other_keys()
    {
        var clock = new TestClock();
        var engine = new CommandProcessor(clock, memory: new MemoryOptions(400));
        Ok(Run(engine, "SET", "one", "kept", "PX", "1000"));
        Ok(Run(engine, "SET", "two", "kept"));
        Assert.StartsWith("OOM", Assert.IsType<RespReply.Error>(Run(engine, "SET", "one", new string('x', 500))).Message);
        Assert.Equal("kept", Bulk(Run(engine, "GET", "one")));
        Assert.Equal("kept", Bulk(Run(engine, "GET", "two")));
        Assert.Equal(1000, Integer(Run(engine, "PTTL", "one")));
    }

    [Theory]
    [InlineData("Lru")]
    [InlineData("Lfu")]
    public void Eviction_keeps_the_more_recent_or_frequently_used_key(string policy)
    {
        var engine = new CommandProcessor(new TestClock(), memory: new MemoryOptions(300, Enum.Parse<EvictionPolicy>(policy)));
        Ok(Run(engine, "SET", "cold", "c"));
        Ok(Run(engine, "SET", "hot", "h"));
        Run(engine, "GET", "hot");
        Run(engine, "GET", "hot");
        Ok(Run(engine, "SET", "new", "n"));
        Assert.Null(Bulk(Run(engine, "GET", "cold")));
        Assert.Equal("h", Bulk(Run(engine, "GET", "hot")));
        Assert.Equal("n", Bulk(Run(engine, "GET", "new")));
    }

    [Fact]
    public void Backlog_returns_the_next_mutation_or_a_snapshot_if_the_offset_was_evicted()
    {
        var feed = new ReplicationFeed(maximumBacklogBytes: 6);
        feed.Publish(1, [1, 1, 1]);
        feed.Publish(2, [2, 2, 2]);
        feed.Publish(3, [3, 3, 3]);
        byte[] Snapshot() => [9];
        var missed = Assert.IsType<RespReply.Array>(feed.Pull(feed.Epoch, 0, 3, Snapshot));
        Assert.Equal(new byte[] { 9 }, Assert.IsType<RespReply.Bulk>(missed.Items[2]).Value);
        var next = Assert.IsType<RespReply.Array>(feed.Pull(feed.Epoch, 1, 3, Snapshot));
        Assert.Equal(2, Integer(next.Items[1]));
        Assert.Equal(new byte[] { 2, 2, 2 }, Assert.IsType<RespReply.Bulk>(next.Items[2]).Value);
        Assert.Null(Assert.IsType<RespReply.Bulk>(Assert.IsType<RespReply.Array>(feed.Pull(feed.Epoch, 3, 3, Snapshot)).Items[2]).Value);
    }

    [Fact]
    public void A_stalled_subscriber_cannot_grow_its_queue_without_bound()
    {
        var engine = new CommandProcessor(TimeProvider.System);
        var disconnected = false;
        var subscriber = new ClientSession(() => disconnected = true);
        var publisher = new ClientSession(() => { });
        Assert.Null(Call(engine, subscriber, "SUBSCRIBE", "channel"));
        for (var i = 0; i < 63; i++)
            Assert.Equal(1, Integer(Call(engine, publisher, "PUBLISH", "channel", "message")));
        Assert.Equal(0, Integer(Call(engine, publisher, "PUBLISH", "channel", "overflow")));
        Assert.True(disconnected);
        engine.Disconnect(subscriber);
        Assert.Equal(0, Integer(Call(engine, publisher, "PUBLISH", "channel", "next")));
    }

    private static RespReply Run(CommandProcessor engine, params string[] args) =>
        engine.Execute(Array.ConvertAll(args, Encoding.UTF8.GetBytes));

    private static RespReply? Call(CommandProcessor engine, ClientSession session, params string[] args) =>
        engine.Execute(Array.ConvertAll(args, Encoding.UTF8.GetBytes), session);

    private static long Integer(RespReply? reply) => Assert.IsType<RespReply.Integer>(reply).Value;
    private static string Simple(RespReply? reply) => Assert.IsType<RespReply.Simple>(reply).Value;
    private static void Ok(RespReply? reply) => Assert.Equal("OK", Simple(reply));

    private static string? Bulk(RespReply? reply) =>
        Assert.IsType<RespReply.Bulk>(reply).Value is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddYears(50).AddMilliseconds(Milliseconds);
    }

    private sealed class ScratchDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("miniredis-tests-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
