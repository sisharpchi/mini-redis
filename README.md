# Mini Redis in C#

A small Redis-style server you can read from end to end. Build it with .NET 10 and use the included RESP2 CLI. The implementation covers five data types, TTL, durable recovery, eviction, transactions, Pub/Sub, and read-only replication. The learning guide follows James Smith’s [Build Your Own Redis with C/C++](https://build-your-own.org/redis/).

## Run it

Open [MiniRedis.slnx](MiniRedis.slnx) in Visual Studio or run these commands from the repository root with the .NET 10 SDK or newer.

```powershell
dotnet build MiniRedis.slnx
dotnet run --project src/MiniRedis.Server
```

Leave the server running. In a second terminal, try the CLI.

```powershell
dotnet run --project src/MiniRedis.Cli -- PING
dotnet run --project src/MiniRedis.Cli -- SET name "Ada Lovelace"
dotnet run --project src/MiniRedis.Cli -- GET name
```

You should see `PONG`, `OK`, and `"Ada Lovelace"`. With the default flags the server listens on `127.0.0.1:6379` and keeps data in memory. Use `--data-dir ./data` for persistence. If the port is busy, start the server with `-- 6380` and put `--port 6380` before the CLI command.

## Learn and verify

Start with the [documentation guide](docs/README.md) or jump into the [first command walkthrough](docs/PROTOCOL.md#follow-set-name-ada). See the [command specification](docs/specification.md) and [operations guide](docs/OPERATIONS.md) for persistence, replicas, security, and Docker. The [roadmap](docs/ROADMAP.md) records implementation and verification status.

```powershell
dotnet test MiniRedis.slnx
```
