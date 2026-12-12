using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;

namespace MiniRedis.Server.Networking;

internal sealed class ClientConnection(CommandProcessor commands, TimeSpan exchangeTimeout, X509Certificate2? certificate)
{
    public async Task RunAsync(TcpClient client, CancellationToken stopping)
    {
        using (client)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            var session = new ClientSession(lifetime.Cancel);
            try
            {
                client.NoDelay = true;
                var network = client.GetStream();
                using var tls = certificate is null ? null : new SslStream(network, leaveInnerStreamOpen: true);
                if (tls is not null)
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    handshake.CancelAfter(exchangeTimeout);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, handshake.Token);
                }
                Stream stream = tls is not null ? tls : network;
                using var input = new BufferedStream(stream, 8192);
                var reader = new RespReader(input);
                commands.Connect(session);
                var writerTask = SendRepliesAsync(stream, session, lifetime);
                try
                {
                    await ReadCommandsAsync(reader, session, lifetime.Token);
                }
                finally
                {
                    commands.Disconnect(session);
                    session.Outgoing.Writer.TryComplete();
                    await writerTask;
                }
            }
            catch (OperationCanceledException)
            {
                // A timeout or shutdown ends this connection.
            }
            catch (IOException)
            {
                // A client can disconnect in the middle of a read or a write.
            }
            catch (SocketException)
            {
                // Socket setup can fail if the peer disconnects immediately.
            }
            catch (AuthenticationException)
            {
                // A failed TLS handshake ends the connection before reading commands.
            }
        }
    }

    private async Task ReadCommandsAsync(RespReader reader, ClientSession session, CancellationToken lifetime)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        while (!lifetime.IsCancellationRequested)
        {
            read.CancelAfter(session.Subscriptions.Count == 0 ? exchangeTimeout : Timeout.InfiniteTimeSpan);
            byte[][]? command;
            try
            {
                command = await reader.ReadCommandAsync(read.Token);
            }
            catch (RespProtocolException error)
            {
                await session.Outgoing.Writer.WriteAsync(new RespReply.Error($"ERR Protocol error: {error.Message}"), read.Token);
                return;
            }

            if (command is null)
                return;
            var reply = commands.Execute(command, session);
            if (reply is not null)
                await session.Outgoing.Writer.WriteAsync(reply, read.Token);
        }
    }

    private async Task SendRepliesAsync(Stream output, ClientSession session, CancellationTokenSource lifetime)
    {
        using var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var writer = new RespWriter(output);
        try
        {
            await foreach (var reply in session.Outgoing.Reader.ReadAllAsync(lifetime.Token))
            {
                write.CancelAfter(exchangeTimeout);
                await writer.WriteReplyAsync(reply, write.Token);
                write.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }
        finally
        {
            lifetime.Cancel();
        }
    }
}
