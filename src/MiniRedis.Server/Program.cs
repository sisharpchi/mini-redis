using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MiniRedis.Server.Commands;
using MiniRedis.Server.Configuration;
using MiniRedis.Server.Networking;
using MiniRedis.Server.Persistence;
using MiniRedis.Server.Replication;

namespace MiniRedis.Server;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine(ServerOptions.Help);
            return 0;
        }

        ServerOptions options;
        try
        {
            options = ServerOptions.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            Console.Error.WriteLine(ServerOptions.Help);
            return 2;
        }

        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) =>
        {
            e.Cancel = true;
            shutdown.Cancel();
        };
        Console.CancelKeyPress += stop;
        using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            shutdown.Cancel();
        });

        try
        {
            using var durability = options.DataDirectory is { } directory ? new DurableStore(directory, options.Flush) : null;
            using var certificate = options.CertificateFile is { } pfx
                ? X509CertificateLoader.LoadPkcs12FromFile(pfx, Environment.GetEnvironmentVariable("MINIREDIS_TLS_PASSWORD"))
                : null;
            if (certificate is { HasPrivateKey: false })
                throw new CryptographicException("The TLS certificate must include its private key.");
            var commands = new CommandProcessor(TimeProvider.System, durability, options.Memory,
                Secret("MINIREDIS_PASSWORD"), options.Replication, options.Upstream is not null);
            Exception? failure = null;
            commands.StorageFaulted += error =>
            {
                failure = error;
                shutdown.Cancel();
            };
            using var listener = new TcpListener(options.Address, options.Port);
            listener.Start();
            Console.WriteLine($"Mini Redis listening on {listener.LocalEndpoint}. Press Ctrl+C to stop.");
            Log("listening", listener.LocalEndpoint.ToString() ?? "");
            var server = new TcpServer(commands, options.MaxClients, options.Timeout, certificate);
            var upstream = options.Upstream is { } primary
                ? new ReplicaLink(commands, primary, Secret("MINIREDIS_REPLICA_PASSWORD"), detail => Log("replication", detail)).RunAsync(shutdown.Token)
                : Task.CompletedTask;
            try
            {
                await server.RunAsync(listener, shutdown.Token);
            }
            finally
            {
                shutdown.Cancel();
                await upstream;
            }
            if (failure is not null)
                throw new IOException("Persistent storage failed.", failure);
            Log("stopped", "Graceful shutdown.");
            return 0;
        }
        catch (Exception error) when (error is SocketException or IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException)
        {
            Log("startup_or_storage_error", error.GetBaseException().Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }
    }

    private static string? Secret(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } password ? password : null;

    private static void Log(string name, string detail) =>
        Console.Error.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, name, detail }));
}
