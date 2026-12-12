using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using Xunit;

namespace MiniRedis.UnitTests;

public sealed class CollectionTests
{
    private readonly CommandProcessor commands = new(TimeProvider.System);

    [Fact]
    public void Lists_push_and_pop_from_both_ends_and_use_inclusive_ranks()
    {
        Assert.Equal(2, Number("LPUSH", "queue", "b", "a"));
        Assert.Equal(4, Number("RPUSH", "queue", "c", "d"));
        Assert.Equal(["a", "b", "c", "d"], Items("LRANGE", "queue", "0", "-1"));
        Assert.Equal(["b", "c"], Items("LRANGE", "queue", "-3", "-2"));
        Assert.Empty(Items("LRANGE", "queue", "0", long.MinValue.ToString()));
        Assert.Equal("a", Bulk("LPOP", "queue"));
        Assert.Equal("d", Bulk("RPOP", "queue"));
        Assert.Equal("b", Bulk("LPOP", "queue"));
        Assert.Equal("c", Bulk("RPOP", "queue"));
        Assert.Null(Bulk("LPOP", "queue"));
        Assert.Empty(Items("LRANGE", "queue", "0", "-1"));
        Assert.Equal("none", Assert.IsType<RespReply.Simple>(Run("TYPE", "queue")).Value);
    }

    [Fact]
    public void Hashes_count_new_fields_and_return_binary_values()
    {
        byte[] field = [255, 0, 128];
        byte[] value = [0, 13, 10, 128];
        var result = commands.Execute(["HSET"u8.ToArray(), "profile"u8.ToArray(), field, value]);
        Assert.Equal(1, Assert.IsType<RespReply.Integer>(result).Value);
        var lookup = commands.Execute(["HGET"u8.ToArray(), "profile"u8.ToArray(), field.ToArray()]);
        Assert.Equal(value, Assert.IsType<RespReply.Bulk>(lookup).Value);
        Assert.Equal(1, Number("HSET", "profile", "name", "Ada", "name", "Grace"));
        Assert.Equal("Grace", Bulk("HGET", "profile", "name"));
        Assert.Null(Bulk("HGET", "profile", "missing"));
        var fields = Assert.IsType<RespReply.Array>(Run("HGETALL", "profile"));
        Assert.Equal(4, fields.Items.Count);
        Assert.Equal(1, Number("HDEL", "profile", "name", "name"));
        var deletion = commands.Execute(["HDEL"u8.ToArray(), "profile"u8.ToArray(), field.ToArray()]);
        Assert.Equal(1, Assert.IsType<RespReply.Integer>(deletion).Value);
        Assert.Equal("none", Assert.IsType<RespReply.Simple>(Run("TYPE", "profile")).Value);
    }

    [Fact]
    public void Sets_use_member_bytes_and_delete_the_key_when_empty()
    {
        Assert.Equal(2, Number("SADD", "tags", "tcp", "tcp", "resp"));
        Assert.Equal(1, Number("SISMEMBER", "tags", "resp"));
        Assert.Equal(0, Number("SISMEMBER", "tags", "Resp"));
        Assert.Equal(["resp", "tcp"], Items("SMEMBERS", "tags").Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, Number("SREM", "tags", "resp", "resp", "tcp"));
        Assert.Empty(Items("SMEMBERS", "tags"));
        Assert.Equal("none", Assert.IsType<RespReply.Simple>(Run("TYPE", "tags")).Value);
    }

    [Theory]
    [InlineData("LPUSH", "member")]
    [InlineData("HSET", "field", "value")]
    [InlineData("SADD", "member")]
    public void Collections_reject_string_keys(string command, params string[] arguments)
    {
        Run("SET", "key", "value");
        var error = Assert.IsType<RespReply.Error>(Run([command, "key", .. arguments]));
        Assert.StartsWith("WRONGTYPE", error.Message);
        Assert.Equal("value", Bulk("GET", "key"));
    }

    private RespReply Run(params string[] args) => commands.Execute(Array.ConvertAll(args, Encoding.UTF8.GetBytes));

    private long Number(params string[] args) => Assert.IsType<RespReply.Integer>(Run(args)).Value;

    private string? Bulk(params string[] args)
    {
        var value = Assert.IsType<RespReply.Bulk>(Run(args)).Value;
        return value is null ? null : Encoding.UTF8.GetString(value);
    }

    private string[] Items(params string[] args) => Assert.IsType<RespReply.Array>(Run(args)).Items
        .Select(item => Encoding.UTF8.GetString(Assert.IsType<RespReply.Bulk>(item).Value!))
        .ToArray();
}
