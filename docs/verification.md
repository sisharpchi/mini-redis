# Review and verification

Run the checks from the repository root.

```powershell
dotnet build MiniRedis.slnx -c Release -warnaserror
dotnet test MiniRedis.slnx -c Release --no-build
```

[Unit tests](../tests/MiniRedis.UnitTests/MiniRedis.UnitTests.csproj) exercise codec, command, and storage behavior. [Integration tests](../tests/MiniRedis.IntegrationTests/MiniRedis.IntegrationTests.csproj) start a real TCP server on an OS-assigned loopback port and shut it down at the end. Both run through xUnit and `dotnet test`. [GitHub Actions CI](../.github/workflows/ci.yml) defines Windows and Linux checks using the same solution. Hosted verification follows the [release roadmap](ROADMAP.md).

| Check | Evidence it produces |
| --- | --- |
| Protocol | Matches exact request bytes, distinguishes null from empty, reads short chunks and large binary values, and rejects invalid lengths, overflow, truncation, and excessive nesting |
| Commands | Checks case-insensitive dispatch, argument errors, duplicate keys, integer overflow, and conditional writes |
| Collections | Checks list ordering and ranges, binary-safe hash fields, set membership, type errors, and deletion of empty keys |
| Hash table | Forces collisions, adds 600 keys across resizes, deletes keys, and checks for duplicate enumeration |
| Sorted set | Compares 900 seeded mutations against a sorted dictionary model and checks ranks, slices, and atomic rejection of an invalid `ZADD` |
| Expiration | Advances a test clock without sleeping, exercises renewal and persistence, and checks that a sweep unlinks an untouched expired key |
| TCP | Exercises partial requests, pipelining, binary round trips, collection commands, 240 concurrent increments, graceful shutdown, and the 64-client limit |
| Recovery | Replays a snapshot and subsequent AOF transaction, preserves an absolute TTL, truncates an interrupted tail, and rejects checksum corruption |
| Memory and transactions | Tests OOM rollback, TTL preservation, LRU and LFU victims, WATCH conflicts, and the distinction between queue errors and runtime errors |
| Pub/Sub | Verifies two-subscriber TCP fan-out, unsubscribe, and a fixed queue for stalled subscribers |
| Replication | Exercises full sync, incremental catch-up after reconnect, out-of-backlog fallback, and read-only replies |
| Security | Rejects an untrusted TLS certificate and unauthenticated commands, then verifies a trusted TLS connection with a valid AUTH |

## What changed in the code review

- [CommandProcessor.Dispatch](../src/MiniRedis.Server/Commands/CommandProcessor.cs) now lists each command once with its argument check so a new command needs one dispatch entry.
- [Keyspace](../src/MiniRedis.Server/Storage/Keyspace.cs) owns the two places a key can be referenced. Deletion goes through one method that unlinks the heap entry and removes the hash table entry.
- [RespReader](../src/MiniRedis.Protocol/RespReader.cs) rejects signed command array and bulk lengths because RESP2 lengths are unsigned decimal fields.
- [RespWriter](../src/MiniRedis.Protocol/RespWriter.cs) sends through a fixed buffer and writes large payloads directly. Previously, every complete serialized reply was copied into a growing buffer before the first byte was sent.
- [TcpServer](../src/MiniRedis.Server/Networking/TcpServer.cs) directs shutdown through cancellation and awaits the client handlers. [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs) handles one socket's parse, execution, and reply loop.

## Manual CLI check

Start the server using the [root instructions](../README.md#run-it). Use the CLI to run `PING`, `SET name Ada`, `GET name`, and `GET absent`. You should see `PONG`, `OK`, `"Ada"`, and `(nil)`. The [PowerShell pipelining exercise](PROTOCOL.md#try-pipelining) prints two raw `+PONG` replies.

On a machine with the upstream CLI installed, try `redis-cli -2 -h 127.0.0.1 -p 6379 PING`. The built-in CLI and raw TCP tests provide a local check when `redis-cli` is unavailable.

## Release checks

- `dotnet build MiniRedis.slnx -c Release -warnaserror` passed with zero warnings on Windows and in the .NET 10 Linux SDK container.
- `dotnet test MiniRedis.slnx -c Release --no-build` passed 33 unit tests and 5 TCP integration tests in both environments.
- The Docker smoke test verifies a non-root process, its health probe, upstream `redis-cli`, and data recovery after a forced stop. [Smoke script](../scripts/verify-container.ps1)
- The server and CLI extracted from the local ZIP exchanged PING and PONG. The ZIP also includes the MIT license. [Packaging script](../scripts/package.ps1)
- [Performance measurements](PERFORMANCE.md) record TCP throughput, latency, and codec allocations.

The checks cover the local behavior of [the documented command subset](specification.md). The [C/C++ map](book-notes.md) follows the supplied source archive. The original chapter 13 heap test passed with MSVC. The portable C++ frame example also built with MSVC, and its 30 output bytes match the frame shown in the protocol lesson.
