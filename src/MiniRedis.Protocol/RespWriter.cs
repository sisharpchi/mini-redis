using System.Globalization;
using System.Text;

namespace MiniRedis.Protocol;

public sealed class RespWriter(Stream output)
{
    private static readonly byte[] LineEnding = "\r\n"u8.ToArray();
    private readonly byte[] buffer = new byte[8192];
    private int bufferedBytes;

    public async ValueTask WriteCommandAsync(byte[][] arguments, CancellationToken token)
    {
        await WriteLineAsync('*', Format(arguments.Length), token);
        foreach (var argument in arguments)
            await WriteBulkAsync(argument, token);
        await FlushAsync(token);
    }

    public async ValueTask WriteReplyAsync(RespReply reply, CancellationToken token)
    {
        await WriteValueAsync(reply, token);
        await FlushAsync(token);
    }

    private async ValueTask WriteValueAsync(RespReply reply, CancellationToken token)
    {
        switch (reply)
        {
            case RespReply.Simple simple:
                await WriteLineAsync('+', simple.Value, token);
                break;
            case RespReply.Error error:
                await WriteLineAsync('-', error.Message, token);
                break;
            case RespReply.Integer integer:
                await WriteLineAsync(':', Format(integer.Value), token);
                break;
            case RespReply.Bulk bulk:
                await WriteBulkAsync(bulk.Value, token);
                break;
            case RespReply.Array array:
                await WriteLineAsync('*', Format(array.Items.Count), token);
                foreach (var item in array.Items)
                    await WriteValueAsync(item, token);
                break;
            case RespReply.NullArray:
                await WriteLineAsync('*', "-1", token);
                break;
            default:
                throw new ArgumentException("Unknown RESP reply type.", nameof(reply));
        }
    }

    private async ValueTask WriteBulkAsync(byte[]? value, CancellationToken token)
    {
        if (value is null)
        {
            await WriteLineAsync('$', "-1", token);
            return;
        }

        await WriteLineAsync('$', Format(value.Length), token);
        await AppendAsync(value, token);
        await AppendAsync(LineEnding, token);
    }

    private ValueTask WriteLineAsync(char prefix, string text, CancellationToken token) =>
        AppendAsync(Encoding.UTF8.GetBytes($"{prefix}{text}\r\n"), token);

    private async ValueTask AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length > buffer.Length - bufferedBytes)
            await FlushAsync(token);

        // A large bulk value already owns its byte array, so write it directly.
        if (bytes.Length >= buffer.Length)
        {
            await output.WriteAsync(bytes, token);
            return;
        }

        bytes.CopyTo(buffer.AsMemory(bufferedBytes));
        bufferedBytes += bytes.Length;
    }

    private async ValueTask FlushAsync(CancellationToken token)
    {
        if (bufferedBytes == 0)
            return;
        await output.WriteAsync(buffer.AsMemory(0, bufferedBytes), token);
        bufferedBytes = 0;
    }

    private static string Format(long number) => number.ToString(CultureInfo.InvariantCulture);
}
