using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using MiniRedis.Server.Commands;

namespace MiniRedis.Server.Networking;

internal sealed class TcpServer(CommandProcessor commands, int maxClients = 64, TimeSpan? timeout = null,
    X509Certificate2? certificate = null)
{
    public async Task RunAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stopping.Token;
        var clients = new List<Task>();
        var connection = new ClientConnection(commands, timeout ?? TimeSpan.FromSeconds(60), certificate);
        var expiration = SweepAsync(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                for (var i = clients.Count - 1; i >= 0; i--)
                {
                    if (!clients[i].IsCompleted)
                        continue;
                    await clients[i];
                    clients.RemoveAt(i);
                }

                if (clients.Count == maxClients)
                {
                    await Task.WhenAny(clients);
                    continue;
                }

                var client = await listener.AcceptTcpClientAsync(token);
                clients.Add(Task.Run(() => connection.RunAsync(client, token)));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The listener stops accepting new clients when shutdown is requested.
        }
        finally
        {
            stopping.Cancel();
            clients.Add(expiration);
            await Task.WhenAll(clients);
        }
    }

    private async Task SweepAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                commands.SweepExpired();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Shutdown ends the expiration loop.
        }
    }
}
