using System.Text;
using MiniRedis.Protocol;
using Xunit;

namespace MiniRedis.UnitTests;

public sealed class ProtocolBoundaryTests
{
    [Fact]
    public async Task Reader_assembles_short_reads_and_leaves_the_next_frame()
    {
        byte[] binary = [0, 13, 10, 128, 255];
        using var buffer = new MemoryStream();
        var writer = new RespWriter(buffer);
        await writer.WriteCommandAsync(["SET"u8.ToArray(), "name"u8.ToArray(), binary], default);
        await writer.WriteCommandAsync(["PING"u8.ToArray()], default);

        using var input = new ChunkedStream(buffer.ToArray());
        var reader = new RespReader(input);
        var command = await reader.ReadCommandAsync(default);
        Assert.NotNull(command);
        Assert.Equal(binary, command[2]);
        var ping = await reader.ReadCommandAsync(default);
        Assert.NotNull(ping);
        Assert.Equal("PING"u8.ToArray(), Assert.Single(ping));
        Assert.Null(await reader.ReadCommandAsync(default));
    }

    [Theory]
    [InlineData("*0\r\n")]
    [InlineData("*+1\r\n")]
    [InlineData("*1025\r\n")]
    [InlineData("*1\r\n$9223372036854775808\r\n")]
    [InlineData("*1\r\n$1048576\r\n")]
    [InlineData("*1\r\n$1\r\na\rX")]
    public async Task Commands_reject_invalid_headers_and_oversized_frames(string frame)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(frame));
        var reader = new RespReader(stream);
        await Assert.ThrowsAsync<RespProtocolException>(async () => await reader.ReadCommandAsync(default));
    }

    [Fact]
    public async Task Incomplete_payload_is_distinct_from_a_clean_disconnect()
    {
        using var stream = new MemoryStream("*1\r\n$4\r\nPI"u8.ToArray());
        var reader = new RespReader(stream);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadCommandAsync(default));
    }

    [Fact]
    public async Task Replies_distinguish_empty_arrays_null_arrays_and_null_bulk_strings()
    {
        using var stream = new MemoryStream();
        var writer = new RespWriter(stream);
        await writer.WriteReplyAsync(new RespReply.Array([
            new RespReply.Array([]), new RespReply.NullArray(), new RespReply.Bulk(null)
        ]), default);
        Assert.Equal("*3\r\n*0\r\n*-1\r\n$-1\r\n"u8.ToArray(), stream.ToArray());

        stream.Position = 0;
        var reader = new RespReader(stream);
        var reply = Assert.IsType<RespReply.Array>(await reader.ReadReplyAsync(default));
        Assert.Empty(Assert.IsType<RespReply.Array>(reply.Items[0]).Items);
        Assert.IsType<RespReply.NullArray>(reply.Items[1]);
        Assert.Null(Assert.IsType<RespReply.Bulk>(reply.Items[2]).Value);
    }

    [Fact]
    public async Task Reply_reader_rejects_excessive_nesting()
    {
        var frame = string.Concat(Enumerable.Repeat("*1\r\n", 8)) + "+OK\r\n";
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(frame));
        var reader = new RespReader(stream);
        await Assert.ThrowsAsync<RespProtocolException>(async () => await reader.ReadReplyAsync(default));
    }

    [Fact]
    public async Task Reply_reader_rejects_an_array_with_too_many_elements()
    {
        using var stream = new MemoryStream("*100001\r\n"u8.ToArray());
        var reader = new RespReader(stream);
        await Assert.ThrowsAsync<RespProtocolException>(async () => await reader.ReadReplyAsync(default));
    }

    [Fact]
    public async Task Random_binary_payloads_and_truncations_do_not_escape_the_parser_contract()
    {
        var random = new Random(2961);
        for (var sample = 0; sample < 200; sample++)
        {
            byte[] value = new byte[random.Next(1, 256)];
            random.NextBytes(value);
            using var output = new MemoryStream();
            var writer = new RespWriter(output);
            await writer.WriteCommandAsync(["ECHO"u8.ToArray(), value], default);
            var wire = output.ToArray();
            using var complete = new ChunkedStream(wire);
            var reader = new RespReader(complete);
            var args = await reader.ReadCommandAsync(default);
            Assert.NotNull(args);
            Assert.Equal(value, args[1]);

            using var truncated = new ChunkedStream(wire[..random.Next(1, wire.Length)]);
            var parser = new RespReader(truncated);
            var error = await Record.ExceptionAsync(async () => await parser.ReadCommandAsync(default));
            Assert.True(error is RespProtocolException or EndOfStreamException);
        }
    }

    private sealed class ChunkedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
    }
}
