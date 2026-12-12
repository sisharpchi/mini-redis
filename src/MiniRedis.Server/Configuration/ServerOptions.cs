using System.Globalization;
using System.Net;
using MiniRedis.Server.Persistence;

namespace MiniRedis.Server.Configuration;

internal sealed class ServerOptions
{
    public const string Help = """
        MiniRedis.Server [port] [options]
          --bind IP                 default 127.0.0.1
          --port PORT               default 6379 (0 chooses an available port)
          --data-dir PATH           enable AOF and snapshots
          --fsync always|everysec|no
          --maxmemory BYTES         0 leaves the global budget disabled
          --eviction noeviction|lru|lfu
          --replication            serve MiniRedis replicas
          --replicaof redis://HOST:PORT or rediss://HOST:PORT
          --tls-pfx PATH            present a PKCS#12 certificate
          --maxclients COUNT        default 64
          --timeout-ms MS           default 60000
        Secrets are read from MINIREDIS_PASSWORD, MINIREDIS_TLS_PASSWORD,
        and MINIREDIS_REPLICA_PASSWORD.
        """;

    public IPAddress Address { get; private set; } = IPAddress.Loopback;
    public int Port { get; private set; } = 6379;
    public string? DataDirectory { get; private set; }
    public FlushPolicy Flush { get; private set; } = FlushPolicy.Always;
    public MemoryOptions Memory { get; private set; } = new();
    public bool Replication { get; private set; }
    public Uri? Upstream { get; private set; }
    public string? CertificateFile { get; private set; }
    public int MaxClients { get; private set; } = 64;
    public TimeSpan Timeout { get; private set; } = TimeSpan.FromSeconds(60);

    public static ServerOptions Parse(string[] args)
    {
        var options = new ServerOptions();
        var start = 0;
        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            options.Port = (int)Number(args[0], 0, 65535, "port");
            start = 1;
        }
        for (var i = start; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--replication")
            {
                options.Replication = true;
                continue;
            }
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value or unknown option {name}.");
            var value = args[++i];
            switch (name)
            {
                case "--bind":
                    options.Address = IPAddress.TryParse(value, out var address) ? address
                        : throw new ArgumentException("Use a numeric IPv4 or IPv6 bind address.");
                    break;
                case "--port":
                    options.Port = (int)Number(value, 0, 65535, name);
                    break;
                case "--data-dir":
                    options.DataDirectory = value;
                    break;
                case "--fsync":
                    options.Flush = value switch
                    {
                        "always" => FlushPolicy.Always,
                        "everysec" => FlushPolicy.EverySecond,
                        "no" => FlushPolicy.No,
                        _ => throw new ArgumentException("Use always, everysec, or no for --fsync.")
                    };
                    break;
                case "--maxmemory":
                    options.Memory = options.Memory with { MaxBytes = Number(value, 0, long.MaxValue, name) };
                    break;
                case "--eviction":
                    options.Memory = options.Memory with { Policy = value switch
                    {
                        "noeviction" => EvictionPolicy.NoEviction,
                        "lru" => EvictionPolicy.Lru,
                        "lfu" => EvictionPolicy.Lfu,
                        _ => throw new ArgumentException("Use noeviction, lru, or lfu for --eviction.")
                    } };
                    break;
                case "--replicaof":
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var primary)
                        || primary.Scheme is not ("redis" or "rediss") || primary.Port is < 1 or > 65535
                        || primary.Host.Length == 0 || primary.UserInfo.Length > 0 || primary.AbsolutePath != "/"
                        || primary.Query.Length > 0 || primary.Fragment.Length > 0)
                        throw new ArgumentException("Use redis://host:port or rediss://host:port for --replicaof.");
                    options.Upstream = primary;
                    break;
                case "--tls-pfx":
                    options.CertificateFile = value;
                    break;
                case "--maxclients":
                    options.MaxClients = (int)Number(value, 1, 4096, name);
                    break;
                case "--timeout-ms":
                    options.Timeout = TimeSpan.FromMilliseconds(Number(value, 1, 3_600_000, name));
                    break;
                default:
                    throw new ArgumentException($"Unknown option {name}.");
            }
        }
        if (options.Replication && options.Upstream is not null)
            throw new ArgumentException("Choose either primary replication or replica mode.");
        if (options.Upstream is not null && options.Memory.MaxBytes > 0)
            throw new ArgumentException("Configure maxmemory on the primary so replicas preserve its data.");
        return options;
    }

    private static long Number(string text, long minimum, long max, string option) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= max
            ? value : throw new ArgumentException($"Invalid number for {option}.");
}
