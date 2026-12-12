using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MiniRedis.Protocol;

namespace MiniRedis.Cli;

internal static class RedisCli
{
    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> RunAsync(string host, int port, bool encrypted, string[] words)
    {
        using var stopping = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        ConsoleCancelEventHandler stop = (_, e) =>
        {
            e.Cancel = true;
            stopping.Cancel();
        };
        Console.CancelKeyPress += stop;
        var token = deadline.Token;
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, token);
            var network = client.GetStream();
            using var tls = encrypted ? new SslStream(network, leaveInnerStreamOpen: true) : null;
            if (tls is not null)
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, token);
            Stream stream = tls is not null ? tls : network;
            using var input = new BufferedStream(stream, 8192);
            var writer = new RespWriter(stream);
            var reader = new RespReader(input);
            if (Environment.GetEnvironmentVariable("MINIREDIS_PASSWORD") is { Length: > 0 } password)
            {
                await writer.WriteCommandAsync(["AUTH"u8.ToArray(), Encoding.UTF8.GetBytes(password)], token);
                if (Print(await reader.ReadReplyAsync(token), showValue: false) != 0)
                    return 1;
            }
            var arguments = Array.ConvertAll(words, Encoding.UTF8.GetBytes);
            await writer.WriteCommandAsync(arguments, token);
            var status = Print(await reader.ReadReplyAsync(token), showValue: true);
            if (status == 0 && words[0].Equals("SUBSCRIBE", StringComparison.OrdinalIgnoreCase))
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                while (!token.IsCancellationRequested)
                {
                    if (Print(await reader.ReadReplyAsync(token), showValue: true) != 0)
                        return 1;
                }
            }
            return status;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Console.Error.WriteLine("The server did not reply within 10 seconds.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }
    }

    private static int Print(RespReply reply, bool showValue)
    {
        if (reply is RespReply.Error error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        if (showValue)
            Console.WriteLine(Display(reply));
        return 0;
    }

    private static string Display(RespReply reply) => reply switch
    {
        RespReply.Simple simple => simple.Value,
        RespReply.Error error => error.Message,
        RespReply.Integer integer => integer.Value.ToString(CultureInfo.InvariantCulture),
        RespReply.Bulk { Value: null } or RespReply.NullArray => "(nil)",
        RespReply.Bulk bulk => JsonSerializer.Serialize(Encoding.UTF8.GetString(bulk.Value), DisplayOptions),
        RespReply.Array array => "[" + string.Join(", ", array.Items.Select(Display)) + "]",
        _ => throw new InvalidOperationException("Unexpected reply type.")
    };
}
