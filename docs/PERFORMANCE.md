# Measure MiniRedis

Start the Release server on loopback, with persistence disabled unless the goal is to measure durable writes.

```powershell
dotnet run --project src/MiniRedis.Server -c Release
```

In a separate terminal, run the TCP benchmark with the same request count at each pipeline depth. It validates each `PONG` and reports throughput and batch round-trip p50, p95, and p99. At depth 1, a batch has one request.

```powershell
dotnet run --project benchmarks/MiniRedis.Benchmarks -c Release -- --tcp 6379 10000 1
dotnet run --project benchmarks/MiniRedis.Benchmarks -c Release -- --tcp 6379 10000 16
```

Use BenchmarkDotNet for codec time and managed allocations.

```powershell
dotnet run --project benchmarks/MiniRedis.Benchmarks -c Release -- --filter '*ProtocolBenchmarks*' --job Short
```

For an upstream client workload on the same listener, constrain `redis-benchmark` to supported commands.

```text
redis-benchmark -h 127.0.0.1 -p 6379 -n 10000 -c 10 -t 'ping,set,get'
```

Run comparable measurements on the same machine, with the same payload, client count, persistence policy, and TLS settings. The server uses buffered reads, span-based header parsing, a buffered writer, and ordered pipelining. A persistent or replicated collection mutation serializes the resulting key state. Writes can therefore do work proportional to the collection size. Use the benchmarks to find a bottleneck before considering pooling or pipelines. [BenchmarkDotNet documentation](https://benchmarkdotnet.org/articles/guides/getting-started.html)

## Local baseline

One Release run on a Windows 11 workstation with an Intel i5-12450H and .NET 10.0.15 measured 10,000 PINGs over one loopback connection. Persistence and TLS were disabled. Batch latency includes all replies in that batch.

| Pipeline depth | Requests per second | Batch p50 | Batch p95 | Batch p99 |
| --- | ---: | ---: | ---: | ---: |
| 1 | 6,723 | 0.125 ms | 0.232 ms | 0.478 ms |
| 16 | 25,972 | 0.605 ms | 0.858 ms | 1.441 ms |

The BenchmarkDotNet short run measured 834.8 ns and 144 B of managed allocations to parse a small `SET` frame. Writing a three-byte bulk reply measured 172.6 ns and 64 B. These two measurements used memory streams, so they exclude sockets and storage.

The upstream client completed 1,000 requests per workload with four connections against the Docker image. The image used `always` durability. RESP-array PING measured 22,222 requests/sec, GET measured 25,000 requests/sec, and SET measured 622 requests/sec. The SET figure includes the disk flush. These container results use a different workload from the single-connection Windows baseline.
