using System.Diagnostics;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using MiniRedis.Protocol;

if (args.Length == 0 || args[0] != "--tcp")
{
    BenchmarkSwitcher.FromAssembly(typeof(ProtocolBenchmarks).Assembly).Run(args);
    return 0;
}

if (args.Length != 4 || !int.TryParse(args[1], out var port) || port is < 1 or > 65535
    || !int.TryParse(args[2], out var count) || count is < 100 or > 1_000_000
    || !int.TryParse(args[3], out var batch) || batch is < 1 or > 1024)
{
    Console.Error.WriteLine("Use --tcp port request-count (100–1000000) pipeline-depth (1–1024).");
    return 2;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var token = deadline.Token;
using var client = new TcpClient { NoDelay = true };
await client.ConnectAsync("127.0.0.1", port, token);
var stream = client.GetStream();
using var input = new BufferedStream(stream, 8192);
var reader = new RespReader(input);
var pipeline = new byte[batch * 14];
for (var i = 0; i < batch; i++)
    "*1\r\n$4\r\nPING\r\n"u8.CopyTo(pipeline.AsSpan(i * 14));

async Task Batch(int size)
{
    await stream.WriteAsync(pipeline.AsMemory(0, size * 14), token);
    for (var index = 0; index < size; index++)
    {
        if (await reader.ReadReplyAsync(token) is not RespReply.Simple("PONG"))
            throw new InvalidDataException("Unexpected PING reply.");
    }
}

for (var warmup = 0; warmup < 10; warmup++)
    await Batch(batch);
var samples = new double[(count + batch - 1) / batch];
var begin = Stopwatch.GetTimestamp();
for (var index = 0; index < samples.Length; index++)
{
    var start = Stopwatch.GetTimestamp();
    await Batch(Math.Min(batch, count - index * batch));
    samples[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
var seconds = Stopwatch.GetElapsedTime(begin).TotalSeconds;
Array.Sort(samples);
double Percentile(double proportion) => samples[(int)Math.Ceiling(samples.Length * proportion) - 1];
Console.WriteLine($"PING, {count:N0} requests, pipeline depth {batch}, {count / seconds:N0} requests/sec");
Console.WriteLine($"Batch latency p50 {Percentile(0.50):F3} ms, p95 {Percentile(0.95):F3} ms, p99 {Percentile(0.99):F3} ms");
return 0;

[MemoryDiagnoser]
public class ProtocolBenchmarks
{
    private readonly MemoryStream input = new("*3\r\n$3\r\nSET\r\n$4\r\nname\r\n$3\r\nAda\r\n"u8.ToArray());
    private readonly MemoryStream output = new(256);
    private readonly RespReader reader;
    private readonly RespWriter writer;
    private readonly RespReply reply = new RespReply.Bulk("Ada"u8.ToArray());

    public ProtocolBenchmarks()
    {
        reader = new RespReader(input);
        writer = new RespWriter(output);
    }

    [Benchmark]
    public ValueTask<byte[][]?> ReadSet()
    {
        input.Position = 0;
        return reader.ReadCommandAsync(default);
    }

    [Benchmark]
    public ValueTask WriteBulkReply()
    {
        output.Position = 0;
        return writer.WriteReplyAsync(reply, default);
    }
}
