using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using MiniRedis.Protocol;

namespace MiniRedis.Cli;

internal static class Program
{
    private const string Usage = "dotnet run --project src/MiniRedis.Cli -- [--host host] [--port port] [--tls] command [arguments...]";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var port = 6379;
        var host = "127.0.0.1";
        var tls = false;
        var index = 0;
        while (index < args.Length && args[index].StartsWith("--", StringComparison.Ordinal))
        {
            switch (args[index++])
            {
                case "--tls":
                    tls = true;
                    break;
                case "--host" when index < args.Length:
                    host = args[index++];
                    break;
                case "--port" when index < args.Length
                    && int.TryParse(args[index], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                    && port is >= 1 and <= 65535:
                    index++;
                    break;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }

        if (index == args.Length)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            return await RedisCli.RunAsync(host, port, tls, args[index..]);
        }
        catch (Exception error) when (error is SocketException or IOException or RespProtocolException or AuthenticationException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
