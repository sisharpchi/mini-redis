using System.Buffers.Text;
using System.Text;

namespace MiniRedis.Protocol;

public sealed class RespReader(Stream input, int maxReplyBytes = 16 * 1024 * 1024,
    int maxReplyBulkBytes = 1024 * 1024)
{
    private const int MaxCommandBytes = 1024 * 1024;
    private const int MaxArguments = 1024;
    private const int MaxReplyItems = 100_000;
    private readonly byte[] singleByte = new byte[1];
    private readonly byte[] line = new byte[256];
    private int bytesRead;
    private int frameByteLimit;

    public async ValueTask<byte[][]?> ReadCommandAsync(CancellationToken token)
    {
        bytesRead = 0;
        frameByteLimit = MaxCommandBytes;
        var marker = await ReadByteAsync(token);
        if (marker == -1)
            return null;
        if (marker is 'P' or 'p')
        {
            var tail = await ReadTextAsync(token);
            Require(tail.Equals("ING", StringComparison.OrdinalIgnoreCase), "only bare PING is supported in inline mode");
            return ["PING"u8.ToArray()];
        }
        Require(marker == '*', "expected a command array");

        var count = await ReadNumberAsync(token, allowSign: false);
        Require(count is > 0 and <= MaxArguments, "invalid command array length");

        var arguments = new byte[(int)count][];
        for (var i = 0; i < arguments.Length; i++)
        {
            Require(await ReadByteAsync(token) == '$', "expected a bulk string argument");
            var length = await ReadNumberAsync(token, allowSign: false);
            Require(length >= 0 && length <= MaxCommandBytes - bytesRead - 2,
                "invalid bulk length or command exceeds 1 MiB");
            arguments[i] = await ReadBulkAsync((int)length, token);
        }

        return arguments;
    }

    public ValueTask<RespReply> ReadReplyAsync(CancellationToken token)
    {
        bytesRead = 0;
        frameByteLimit = maxReplyBytes;
        return ReadReplyAsync(token, depth: 0);
    }

    private async ValueTask<RespReply> ReadReplyAsync(CancellationToken token, int depth)
    {
        Require(depth < 8, "reply nesting limit exceeded");
        switch (await ReadByteAsync(token))
        {
            case '+':
                return new RespReply.Simple(await ReadTextAsync(token));
            case '-':
                return new RespReply.Error(await ReadTextAsync(token));
            case ':':
                return new RespReply.Integer(await ReadNumberAsync(token));
            case '$':
                var length = await ReadNumberAsync(token, allowNull: true, allowSign: false);
                if (length == -1)
                    return new RespReply.Bulk(null);
                Require(length <= maxReplyBulkBytes && length <= frameByteLimit - bytesRead - 2, "invalid reply bulk length");
                return new RespReply.Bulk(await ReadBulkAsync((int)length, token));
            case '*':
                var count = await ReadNumberAsync(token, allowNull: true, allowSign: false);
                if (count == -1)
                    return new RespReply.NullArray();
                Require(count <= MaxReplyItems, "invalid reply array length");
                var items = new List<RespReply>();
                for (var i = 0; i < count; i++)
                    items.Add(await ReadReplyAsync(token, depth + 1));
                return new RespReply.Array(items);
            case -1:
                throw new EndOfStreamException("The server closed the connection before sending a reply.");
            default:
                throw new RespProtocolException("unexpected reply type");
        }
    }

    private async ValueTask<byte[]> ReadBulkAsync(int length, CancellationToken token)
    {
        var value = new byte[length];
        await input.ReadExactlyAsync(value, token);
        bytesRead += length;
        Require(await ReadByteAsync(token) == '\r' && await ReadByteAsync(token) == '\n',
            "missing bulk string terminator");
        return value;
    }

    private async ValueTask<string> ReadTextAsync(CancellationToken token)
    {
        var length = await ReadLineAsync(token);
        return Encoding.UTF8.GetString(line, 0, length);
    }

    private async ValueTask<long> ReadNumberAsync(CancellationToken token, bool allowSign = true, bool allowNull = false)
    {
        var length = await ReadLineAsync(token);
        if (allowNull && line.AsSpan(0, length).SequenceEqual("-1"u8))
            return -1;
        Require(length > 0 && (allowSign || (line[0] != '+' && line[0] != '-')), "invalid length or integer");
        Require(Utf8Parser.TryParse(line.AsSpan(0, length), out long value, out var consumed)
            && consumed == length, "invalid length or integer");
        return value;
    }

    private async ValueTask<int> ReadLineAsync(CancellationToken token)
    {
        var length = 0;
        while (true)
        {
            var next = await ReadByteAsync(token);
            if (next == '\r')
            {
                Require(await ReadByteAsync(token) == '\n', "expected CRLF");
                return length;
            }

            Require(next >= 0 && next != '\n', "expected CRLF");
            Require(length < line.Length, "header is too long");
            line[length++] = (byte)next;
        }
    }

    private async ValueTask<int> ReadByteAsync(CancellationToken token)
    {
        if (await input.ReadAsync(singleByte, token) == 0)
            return -1;
        bytesRead++;
        Require(bytesRead <= frameByteLimit, "frame exceeds the size limit");
        return singleByte[0];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new RespProtocolException(message);
    }
}

public sealed class RespProtocolException(string message) : Exception(message);
