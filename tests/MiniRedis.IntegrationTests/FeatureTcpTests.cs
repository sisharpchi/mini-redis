using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MiniRedis.Protocol;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Replication;
using Xunit;

namespace MiniRedis.IntegrationTests;

public sealed class FeatureTcpTests
{
    [Fact]
    public async Task Subscribers_receive_messages_and_can_leave_subscribed_mode()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        await using var server = new RunningServer(new CommandProcessor(TimeProvider.System));
        using var subscriberA = await server.Connect(token);
        using var subscriberB = await server.Connect(token);
        using var publisher = await server.Connect(token);
        var a = new Connection(subscriberA.GetStream());
        var b = new Connection(subscriberB.GetStream());
        var p = new Connection(publisher.GetStream());

        Assert.Equal("subscribe", Bulk(Items(await a.Call(token, "SUBSCRIBE", "news"))[0]));
        Assert.Equal("subscribe", Bulk(Items(await b.Call(token, "SUBSCRIBE", "news"))[0]));
        Assert.IsType<RespReply.Error>(await a.Call(token, "GET", "news"));
        Assert.Equal(2, Assert.IsType<RespReply.Integer>(await p.Call(token, "PUBLISH", "news", "hello")).Value);
        var first = Items(await a.Read(token));
        var second = Items(await b.Read(token));
        Assert.Equal(new[] { "message", "news", "hello" }, first.Select(Bulk).ToArray());
        Assert.Equal(new[] { "message", "news", "hello" }, second.Select(Bulk).ToArray());
        Assert.Equal("unsubscribe", Bulk(Items(await a.Call(token, "UNSUBSCRIBE"))[0]));
        Assert.Equal("PONG", Assert.IsType<RespReply.Simple>(await a.Call(token, "PING")).Value);
        Assert.Equal(1, Assert.IsType<RespReply.Integer>(await p.Call(token, "PUBLISH", "news", "last")).Value);
        Assert.Equal("last", Bulk(Items(await b.Read(token))[2]));
    }

    [Fact]
    public async Task Replica_loads_a_snapshot_resumes_from_offset_and_rejects_writes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var primary = new CommandProcessor(TimeProvider.System, allowReplication: true);
        var replica = new CommandProcessor(TimeProvider.System, replica: true);
        await using var primaryServer = new RunningServer(primary);
        await using var replicaServer = new RunningServer(replica);
        using var primaryClient = await primaryServer.Connect(token);
        using var replicaClient = await replicaServer.Connect(token);
        var p = new Connection(primaryClient.GetStream());
        var r = new Connection(replicaClient.GetStream());
        Assert.IsType<RespReply.Simple>(await p.Call(token, "SET", "value", "snapshot"));
        Assert.IsType<RespReply.Simple>(await p.Call(token, "SET", "ttl", "value", "PX", "8000"));
        var upstream = new Uri($"redis://127.0.0.1:{primaryServer.Port}");
        using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
        var link = new ReplicaLink(replica, upstream, null, _ => { }).RunAsync(first.Token);
        try
        {
            await WaitForValue(r, "value", "snapshot", token);
            var ttl = Assert.IsType<RespReply.Integer>(await r.Call(token, "PTTL", "ttl")).Value;
            Assert.InRange(ttl, 1, 8000);
            Assert.StartsWith("READONLY", Assert.IsType<RespReply.Error>(await r.Call(token, "SET", "value", "bad")).Message);
        }
        finally
        {
            first.Cancel();
            await link.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var stopped = replica.ReplicaPosition;
        await p.Call(token, "SET", "value", "backlog");
        await p.Call(token, "DEL", "ttl");
        using var second = CancellationTokenSource.CreateLinkedTokenSource(token);
        link = new ReplicaLink(replica, upstream, null, _ => { }).RunAsync(second.Token);
        try
        {
            await WaitForValue(r, "value", "backlog", token);
            await WaitForValue(r, "ttl", null, token);
            Assert.Equal(stopped.Epoch, replica.ReplicaPosition.Epoch);
            Assert.Equal(stopped.Offset + 2, replica.ReplicaPosition.Offset);
        }
        finally
        {
            second.Cancel();
            await link.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Tls_validates_the_certificate_and_auth_gates_commands()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), password: null);
        await using var server = new RunningServer(new CommandProcessor(TimeProvider.System, password: "test-secret"), certificate);

        using (var untrusted = await server.Connect(token))
        using (var ssl = new SslStream(untrusted.GetStream()))
        {
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, token));
        }

        using var trusted = await server.Connect(token);
        using var security = new SslStream(trusted.GetStream());
        var validation = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        validation.CustomTrustStore.Add(certificate);
        await security.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost", CertificateChainPolicy = validation
        }, token);
        var client = new Connection(security);
        Assert.StartsWith("NOAUTH", Assert.IsType<RespReply.Error>(await client.Call(token, "PING")).Message);
        Assert.StartsWith("WRONGPASS", Assert.IsType<RespReply.Error>(await client.Call(token, "AUTH", "wrong")).Message);
        Assert.Equal("OK", Assert.IsType<RespReply.Simple>(await client.Call(token, "AUTH", "test-secret")).Value);
        Assert.Equal("PONG", Assert.IsType<RespReply.Simple>(await client.Call(token, "PING")).Value);
    }

    private static async Task WaitForValue(Connection connection, string key, string? expected, CancellationToken token)
    {
        while (Bulk(await connection.Call(token, "GET", key)) != expected)
            await Task.Delay(30, token);
    }

    private static IReadOnlyList<RespReply> Items(RespReply reply) => Assert.IsType<RespReply.Array>(reply).Items;
    private static string? Bulk(RespReply reply) =>
        Assert.IsType<RespReply.Bulk>(reply).Value is { } value ? Encoding.UTF8.GetString(value) : null;

    private sealed class RunningServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly Task task;

        public RunningServer(CommandProcessor engine, X509Certificate2? certificate = null)
        {
            listener.Start();
            task = new TcpServer(engine, certificate: certificate).RunAsync(listener, stopping.Token);
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public async Task<TcpClient> Connect(CancellationToken token)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, Port, token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            stopping.Cancel();
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                listener.Dispose();
                stopping.Dispose();
            }
        }
    }

    private sealed class Connection(Stream stream)
    {
        private readonly RespReader reader = new(stream);
        private readonly RespWriter writer = new(stream);

        public async ValueTask<RespReply> Call(CancellationToken token, params string[] words)
        {
            await writer.WriteCommandAsync(Array.ConvertAll(words, Encoding.UTF8.GetBytes), token);
            return await Read(token);
        }

        public ValueTask<RespReply> Read(CancellationToken token) => reader.ReadReplyAsync(token);
    }
}
