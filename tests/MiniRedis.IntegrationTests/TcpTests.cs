using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Networking;
using Xunit;

namespace MiniRedis.IntegrationTests;

public sealed class TcpTests
{
    [Fact]
    public async Task Tcp_sessions_handle_partial_requests_pipelining_and_cancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var server = new TcpServer(new CommandProcessor(TimeProvider.System));
        var serverTask = server.RunAsync(listener, stopping.Token);
        try
        {
            using var split = await ConnectAsync(port, token);
            using var main = await ConnectAsync(port, token);
            var splitStream = split.GetStream();
            var mainStream = main.GetStream();
            await splitStream.WriteAsync("*1\r\n$4\r\nPI"u8.ToArray(), token);
            await mainStream.WriteAsync("*1\r\n$4\r\nPING\r\n"u8.ToArray(), token);
            await ExpectWireAsync(mainStream, "+PONG\r\n", token);
            await mainStream.WriteAsync("ping\r\n"u8.ToArray(), token);
            await ExpectWireAsync(mainStream, "+PONG\r\n", token);
            await splitStream.WriteAsync("NG\r\n*1\r\n$4\r\nPING\r\n"u8.ToArray(), token);
            await ExpectWireAsync(splitStream, "+PONG\r\n+PONG\r\n", token);

            using var bad = await ConnectAsync(port, token);
            var badStream = bad.GetStream();
            await badStream.WriteAsync("*+1\r\n"u8.ToArray(), token);
            await ExpectWireAsync(badStream, "-ERR Protocol error: invalid length or integer\r\n", token);
            Assert.True(await badStream.ReadAsync(new byte[1], token) == 0, "Invalid framing closes only the offending TCP connection");

            var mainReader = new RespReader(mainStream);
            var mainWriter = new RespWriter(mainStream);
            await mainWriter.WriteCommandAsync(Words("CONFIG", "GET", "appendonly"), token);
            await ExpectWireAsync(mainStream, "*2\r\n$10\r\nappendonly\r\n$2\r\nno\r\n", token);
            await mainWriter.WriteCommandAsync(Words("GET"), token);
            Assert.True(await mainReader.ReadReplyAsync(token) is RespReply.Error, "A command error is a reply");
            await mainWriter.WriteCommandAsync(Words("PING"), token);
            Assert.True(await mainReader.ReadReplyAsync(token) is RespReply.Simple("PONG"), "Command errors leave the connection open");

            byte[] binaryKey = [255, 0, 13, 10];
            var binaryValue = new byte[48 * 1024];
            new Random(43).NextBytes(binaryValue);
            await mainWriter.WriteCommandAsync([Bytes("SET"), binaryKey, binaryValue], token);
            Assert.True(await mainReader.ReadReplyAsync(token) is RespReply.Simple("OK"), "SET accepts a large binary value");
            await mainWriter.WriteCommandAsync([Bytes("GET"), binaryKey.ToArray()], token);
            var binaryReply = await mainReader.ReadReplyAsync(token);
            Assert.True(binaryReply is RespReply.Bulk { Value: { } binaryBytes } && binaryBytes.AsSpan().SequenceEqual(binaryValue),
                "The TCP exchange must preserve all binary key and value bytes");

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => IncrementAsync(port, token)));
            await mainWriter.WriteCommandAsync(Words("GET", "counter"), token);
            var final = await mainReader.ReadReplyAsync(token);
            Assert.True(final is RespReply.Bulk { Value: { } bytes } && Text(bytes) == "240", "Concurrent commands should not lose increments");

            await mainWriter.WriteCommandAsync(Words("LPUSH", "queue", "two", "one"), token);
            await mainWriter.WriteCommandAsync(Words("LRANGE", "queue", "0", "-1"), token);
            await mainWriter.WriteCommandAsync(Words("HSET", "profile", "name", "Ada"), token);
            await mainWriter.WriteCommandAsync(Words("HGET", "profile", "name"), token);
            await mainWriter.WriteCommandAsync(Words("SADD", "tags", "tcp"), token);
            await mainWriter.WriteCommandAsync(Words("SISMEMBER", "tags", "tcp"), token);
            await ExpectWireAsync(mainStream, ":2\r\n*2\r\n$3\r\none\r\n$3\r\ntwo\r\n:1\r\n$3\r\nAda\r\n:1\r\n:1\r\n", token);

            stopping.Cancel();
            await serverTask.WaitAsync(token);
            Assert.True(await splitStream.ReadAsync(new byte[1], token) == 0, "Shutdown closes an idle connection");
        }
        finally
        {
            stopping.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Extra_connection_waits_until_a_handler_slot_is_available()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = new TcpServer(new CommandProcessor(TimeProvider.System)).RunAsync(listener, stopping.Token);
        var clients = new List<TcpClient>();
        var ping = "*1\r\n$4\r\nPING\r\n"u8.ToArray();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                var client = await ConnectAsync(port, token);
                clients.Add(client);
                await client.GetStream().WriteAsync(ping, token);
                await ExpectWireAsync(client.GetStream(), "+PONG\r\n", token);
            }

            using var waiting = await ConnectAsync(port, token);
            await waiting.GetStream().WriteAsync(ping, token);
            var reply = ExpectWireAsync(waiting.GetStream(), "+PONG\r\n", token);
            var observation = Task.Delay(150, token);
            Assert.Same(observation, await Task.WhenAny(reply, observation));
            clients[0].Dispose();
            await reply;
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
            stopping.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task IncrementAsync(int port, CancellationToken token)
    {
        using var client = await ConnectAsync(port, token);
        var stream = client.GetStream();
        var reader = new RespReader(stream);
        var writer = new RespWriter(stream);
        await writer.WriteCommandAsync(Words("ping"), token);
        Assert.Equal("PONG", Assert.IsType<RespReply.Simple>(await reader.ReadReplyAsync(token)).Value);
        var command = Words("INCR", "counter");
        for (var i = 0; i < 30; i++)
        {
            await writer.WriteCommandAsync(command, token);
            Assert.True(await reader.ReadReplyAsync(token) is RespReply.Integer, "INCR should return its new value");
        }
    }

    private static async Task<TcpClient> ConnectAsync(int port, CancellationToken token)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ExpectWireAsync(Stream stream, string expected, CancellationToken token)
    {
        var bytes = new byte[expected.Length];
        await stream.ReadExactlyAsync(bytes, token);
        Assert.True(Text(bytes) == expected, $"Unexpected wire reply {Text(bytes)}");
    }

    private static byte[][] Words(params string[] words) => Array.ConvertAll(words, Bytes);
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
