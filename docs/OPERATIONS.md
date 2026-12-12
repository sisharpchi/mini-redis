# Run MiniRedis 0.1.0

## Local server and durability

```powershell
dotnet run --project src/MiniRedis.Server -- --data-dir ./data --fsync always
dotnet run --project src/MiniRedis.Cli -- SET counter 10
dotnet run --project src/MiniRedis.Cli -- SAVE
```

Use separate terminals for the server and CLI. Restart the server with the same data directory to recover the value. With a data directory, every committed mutation batch goes to `append.aof`. `SAVE` writes `snapshot.mr` and compacts the log. Both use a MiniRedis format with version and checksum validation. Back up both files with the server stopped, or with the directory on a consistent storage snapshot.

| Flush policy | When the server requests disk flush |
| --- | --- |
| `always` | After each committed mutation batch and before sending its reply |
| `everysec` | Approximately once a second while writes are pending, and at a clean shutdown |
| `no` | The OS controls ordinary writes. A clean shutdown flushes pending changes. |

A final partial AOF record is discarded at startup. A complete record with a damaged checksum, damaged header, or missing offset prevents startup. The server stops accepting commands if it cannot append or flush a record. A reply can be lost after a write has reached storage, so retrying a non-idempotent command such as `INCR` may apply it twice.

## Memory

```powershell
dotnet run --project src/MiniRedis.Server -- --maxmemory 67108864 --eviction lru
```

The budget approximates the retained bytes in keys, values, and collection nodes. It excludes network queues, the replica backlog, the runtime heap, and transient copies. `noeviction` returns `OOM` when a write would exceed the budget. `lru` evicts the least recently accessed live key. `lfu` favors more frequently accessed keys, decays counts by one per elapsed minute, and uses recency to break ties. Expired keys are removed first. Entries have an 8 MiB estimated limit and collections have a 16,384-item limit. `INFO` reports the estimate and configured budget.

## Transactions and Pub/Sub

Transactions live on a connection. Use an interactive RESP2 client for this sequence.

```text
WATCH counter
MULTI
INCR counter
DECR counter
EXEC
```

A changed or expired watched key makes `EXEC` return a null array. An invalid queued command leads to `EXECABORT`. Errors from valid commands at execution time are returned in their positions in the reply, with other commands still executed in order. [Redis transactions](https://redis.io/docs/latest/develop/using-commands/transactions/)

To see live Pub/Sub with the included CLI, run these commands in separate terminals.

```powershell
dotnet run --project src/MiniRedis.Cli -- SUBSCRIBE updates
dotnet run --project src/MiniRedis.Cli -- PUBLISH updates "hello"
```

The subscriber prints its acknowledgement and any messages until Ctrl+C. The server delivers messages at most once. It disconnects a subscriber if that connection's 64-reply queue fills. Each connection supports up to 64 channels. [Redis Pub/Sub](https://redis.io/docs/latest/develop/pubsub/)

## Primary and replica

```powershell
dotnet run --project src/MiniRedis.Server -- --port 6379 --replication
dotnet run --project src/MiniRedis.Server -- --port 6380 --replicaof redis://127.0.0.1:6379
```

Run the commands in separate terminals. Write to 6379 and read from 6380. `INFO` reports role, stream offset, acknowledged connections, and lag. Each replica pull acknowledges the previous offset. An epoch change or a missed offset outside the 32 MiB, 4,096-record backlog triggers a full snapshot. A disconnected replica serves its last received state and retries with backoff. Configure the memory budget on the primary. The replication protocol is MiniRedis-specific and uses `MR.SYNC`. Redis PSYNC, cascading replication, automatic failover, and strong consistency are outside its scope. A full snapshot fits within the 128 MiB record limit.

## Authentication, TLS, and limits

The default bind address is `127.0.0.1`. Set `MINIREDIS_PASSWORD` before starting the server to require `AUTH`. The CLI reads the same variable to authenticate on connect. Use distinct process environments when they need different values. `AUTH password` and `AUTH default password` share one account. `PING` also requires authentication when a password is configured.

For a remote process, configure the bind address explicitly and use a trusted PKCS#12 certificate with a private key.

```powershell
dotnet run --project src/MiniRedis.Server -- --bind 0.0.0.0 --tls-pfx ./server.pfx
dotnet run --project src/MiniRedis.Cli -- --host redis.example.test --tls PING
```

Set `MINIREDIS_TLS_PASSWORD` if the certificate file has a password. The CLI validates the server name and certificate chain through the platform trust store. A replica can connect with `rediss://host:port` and reads the upstream password from `MINIREDIS_REPLICA_PASSWORD`. Keep the data directory, TLS key, and process environment readable only by the service account. TLS protects the connection. The snapshot and AOF files contain values in plaintext.

| Boundary | Control |
| --- | --- |
| Unauthenticated command access | Per-connection AUTH and fixed-time digest comparison |
| Transport impersonation and disclosure | Optional TLS and platform certificate validation |
| Slow or oversized traffic | Connection cap, I/O deadline, frame and header bounds, bounded transaction and subscriber queues |
| Malformed persistent input | Validated format version, record length, checksum, offsets, and entry types |
| Secrets in logs | The server logs lifecycle and error information. It never logs command arguments. |

The current scope is a learning server with one password and one keyspace. Treat a trusted network and isolated service account as part of deployment. `--maxclients` defaults to 64, `--timeout-ms` defaults to 60000, and subscribed connections can remain idle while their write deadlines stay active. See [the protocol limits](PROTOCOL.md#frames-and-limits) and the full options with `--help`.

## Docker and release

```powershell
docker build -t mini-redis:0.1.0 .
docker run --name mini-redis -p 127.0.0.1:6379:6379 -v mini-redis-data:/data mini-redis:0.1.0
```

The image runs as the .NET image's non-root application user. It persists data under `/data` and probes the listener with `PING`. If you supply custom options to `docker run`, keep the bind and data options you want. A TLS deployment needs a health command that also uses TLS. Standard output includes the listener address, and standard error records startup failures and replica link changes. See the [changelog](../CHANGELOG.md) and [MIT license](../LICENSE).

Run `./scripts/verify-container.ps1` with PowerShell 7 to check the image with upstream `redis-cli` and recover its data after a forced stop. Run `./scripts/package.ps1` to create `artifacts/MiniRedis-0.1.0.zip`. The ZIP contains the server, CLI, license, release notes, and local startup instructions. It requires the .NET 10 runtime.
