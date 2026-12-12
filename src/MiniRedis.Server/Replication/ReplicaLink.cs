using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Persistence;

namespace MiniRedis.Server.Replication;

internal sealed class ReplicaLink(CommandProcessor commands, Uri primary, string? password, Action<string> log)
{
    public async Task RunAsync(CancellationToken stopping)
    {
        var retry = 250;
        var reportedDown = false;
        while (!stopping.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var token = timeout.Token;
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(primary.IdnHost, primary.Port, token);
                var network = client.GetStream();
                using var tls = primary.Scheme == "rediss" ? new SslStream(network, leaveInnerStreamOpen: true) : null;
                if (tls is not null)
                {
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = primary.IdnHost }, token);
                }
                Stream stream = tls is not null ? tls : network;
                using var input = new BufferedStream(stream, 8192);
                var reader = new RespReader(input, StateCodec.MaximumRecordBytes + 1024, StateCodec.MaximumRecordBytes);
                var writer = new RespWriter(stream);
                if (password is not null)
                {
                    await writer.WriteCommandAsync(["AUTH"u8.ToArray(), Encoding.UTF8.GetBytes(password)], token);
                    if (await reader.ReadReplyAsync(token) is not RespReply.Simple("OK"))
                        throw new AuthenticationException("Primary authentication failed.");
                }
                while (!token.IsCancellationRequested)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var (epoch, offset) = commands.ReplicaPosition;
                    await writer.WriteCommandAsync(["MR.SYNC"u8.ToArray(), Encoding.ASCII.GetBytes(epoch),
                        Encoding.ASCII.GetBytes(offset.ToString(CultureInfo.InvariantCulture))], token);
                    var reply = await reader.ReadReplyAsync(token);
                    if (reply is not RespReply.Array
                        { Items: [RespReply.Bulk { Value: { } epochBytes }, RespReply.Integer(var nextOffset), RespReply.Bulk(var data)] })
                        throw new InvalidDataException("Unexpected replication reply.");
                    var nextEpoch = Encoding.ASCII.GetString(epochBytes);
                    if (!Guid.TryParseExact(nextEpoch, "N", out _) || nextOffset < 0)
                        throw new InvalidDataException("Invalid replication position.");
                    commands.ApplyReplication(nextEpoch, nextOffset, data);
                    if (reportedDown)
                        log("Replication link restored.");
                    reportedDown = false;
                    retry = 250;
                    if (data is null)
                        await Task.Delay(150, token);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or SocketException or AuthenticationException
                or RespProtocolException or OperationCanceledException)
            {
                if (stopping.IsCancellationRequested)
                    return;
                if (!reportedDown)
                    log($"Replication link down ({error.GetType().Name}). Retrying.");
                reportedDown = true;
            }
            try
            {
                await Task.Delay(retry, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            retry = Math.Min(retry * 2, 5000);
        }
    }
}
