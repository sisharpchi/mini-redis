# MiniRedis architecture

## What runs

The server and CLI are separate console applications. The server owns all data. The CLI opens a TCP connection, sends one command, prints one reply, then exits. A separate library gives both applications the same RESP2 reader, writer, and reply types.

```text
MiniRedis.slnx
Directory.Build.props
src/
  MiniRedis.Server/
    Program.cs             Listen on loopback and handle shutdown
    Networking/            TcpServer, ClientConnection, and the timer loop
    Commands/             Validate arguments and run each command
    Storage/              Keyspace, typed entries, hash table, and expiration heap
    Persistence/           Ordered AOF, snapshots, and recovery
    Replication/           Primary backlog and replica link
    PubSub/                Subscribe, unsubscribe, and message fan-out
    Configuration/         Server options and keyspace budget
  MiniRedis.Cli/
    Program.cs             Read terminal arguments
    RedisCli.cs            Send a command and display its reply
  MiniRedis.Protocol/      Shared RESP2 reader, writer, and reply types
tests/
  MiniRedis.UnitTests/     Check the codec, commands, data structures, and TTL
  MiniRedis.IntegrationTests/  Exercise real loopback TCP sessions
benchmarks/
  MiniRedis.Benchmarks/    Codec allocation and TCP latency measurements
docs/
  ARCHITECTURE.md
  ROADMAP.md
  PROTOCOL.md
.github/workflows/ci.yml
Dockerfile
```

Both applications reference `MiniRedis.Protocol`. The protocol library depends only on the .NET base class library. The server's [Keyspace](../src/MiniRedis.Server/Storage/Keyspace.cs) works with bytes and typed entries. The [CommandProcessor](../src/MiniRedis.Server/Commands/CommandProcessor.cs) turns storage results into RESP replies.

```mermaid
flowchart LR
    CLI["CLI process"] <-->|"TCP / RESP2"| Connection["Connection handler"]
    Connection --> Reader["RespReader"]
    Reader --> Commands["CommandProcessor"]
    Commands --> Keyspace["Keyspace"]
    Keyspace --> Hash["Hash table"]
    Keyspace --> Heap["Expiration heap"]
    Hash --> Entry["String, list, hash, set, or sorted set"]
    Entry --> AVL["Sorted-set dictionary and AVL tree"]
    Timer["PeriodicTimer"] --> Commands
    Commands --> Journal["AOF and snapshot"]
    Commands --> Replication["Replica backlog"]
    Commands --> Hub["Subscriptions and bounded reply queues"]
    Commands --> Writer["RespWriter"]
    Writer --> Connection
```

## A connection's life

1. [Server Main](../src/MiniRedis.Server/Program.cs) starts `TcpListener` on `127.0.0.1`. Port 6379 is the default and port 0 requests an available port from the OS.
2. [TcpServer](../src/MiniRedis.Server/Networking/TcpServer.cs) accepts a socket, schedules its handler on the .NET thread pool, and returns to accepting connections. It waits for one handler to finish when 64 are active.
3. [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs) reads one complete command, calls `CommandProcessor.Execute`, and queues its reply on a bounded channel. A single writer sends replies and Pub/Sub notifications in queue order.
4. Read and write deadlines default to 60 seconds. A subscribed connection may wait indefinitely for its next command while the write deadline still protects it from a stalled peer. Synchronous command work runs to completion.
5. When Ctrl+C cancels the server, the pending accept and client I/O wake up, the timer stops, and the server waits for the handlers to exit. Disposing the listener releases the listening socket.

In the book, one thread calls `poll()` to get a list of ready file descriptors. In C#, an awaiting handler yields control while the OS and .NET socket code handle the wait. When bytes arrive, the handler resumes. There is one async handler per accepted client. [.NET TCP sockets](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/sockets/tcp-classes)

## Request lifecycle

```mermaid
sequenceDiagram
    participant C as CLI
    participant T as ClientConnection
    participant R as RESP codec
    participant E as CommandProcessor
    participant S as Keyspace
    C->>T: SET name Ahmadjon
    T->>R: Read the TCP bytes
    R-->>T: Command name and arguments
    T->>E: Execute under the command lock
    E->>S: Store the value
    S-->>E: Entry saved
    E-->>T: Simple string OK
    T->>R: Encode the reply
    T-->>C: +OK
    C->>T: GET name
    T->>E: Execute parsed GET
    E->>S: Find the key and check its TTL
    E-->>T: Bulk string Ahmadjon
    T-->>C: RESP2 bulk reply
```

The OS owns the TCP/IP stack. `TcpListener` and `NetworkStream` expose it to C#, while the codec decides where each application message starts and ends. The bytes may arrive one at a time or several commands at once. [TCP and RESP2 lesson](PROTOCOL.md)

## One command at a time in storage

Two clients may read from or write to their sockets at the same time. Every command takes the same lock in `CommandProcessor.Execute`. The expiration sweep uses that lock too. This lets `INCR` find the value, parse it, add one, and save the new value as one operation. Other commands see the result either before or after that operation.

Socket writes happen after the lock has been released. The reply contains the value or a list built while the command ran. Saved byte arrays are treated as read-only and updates replace them, so a slow socket can finish sending an older reply safely.

The same lock also means a large `KEYS *` or sorted-set range can delay other commands while it builds its reply. The writer sends bytes through an 8 KiB buffer and writes large bulk payloads directly. The keyspace and the list behind a large reply still use memory proportional to their size.

## Data structures

The keyspace maps key bytes to typed entries. A list uses a doubly linked list, a hash uses a field dictionary, and a set uses a hash set. Sorted sets use a member dictionary and an AVL tree. [CollectionCommands](../src/MiniRedis.Server/Commands/CollectionCommands.cs) changes list, hash, and set entries under the command lock. Removing the last item deletes the key and cancels any expiry. [Storage lesson](storage.md)

## Recovery and replication

The default instance keeps values in memory. A data directory enables [the durable store](../src/MiniRedis.Server/Persistence/DurableStore.cs). The engine applies a command under its lock, records the changed key states, and makes the reply available after appending under the selected flush policy. If storage fails, the server shuts down to keep unrecorded state from being served. The same state records drive replication.

**Design choice.** Store the resulting keys rather than replaying the original command arguments. A replica or restarted process can reconstruct a conditional write, an eviction, or an entire transaction from one ordered record. Each record can be larger than the original command because it stores the resulting collection. Absolute expiry travels with the record, while a running process uses a monotonic deadline.

```mermaid
flowchart LR
    M["Mutation under lock"] --> R["Apply in RAM"] --> A["Append resulting state"] --> C["Reply"]
    S["Restart"] --> F["Load snapshot and offset"] --> P["Replay later AOF records"] --> Ready["Ready"]
```

[ReplicaLink](../src/MiniRedis.Server/Replication/ReplicaLink.cs) uses asynchronous catch-up. It requests updates using its previous offset, then applies exactly the next record or replaces its state with a snapshot. The primary epoch distinguishes primary instances. The backlog bounds retained records, and its expiry forces a fresh snapshot. Strong consistency and automatic failover are outside this replication design.

```mermaid
sequenceDiagram
    participant R as Replica
    participant P as Primary
    R->>P: Request stream from last offset
    alt Offset is in the backlog
        P-->>R: Missed mutation records
    else Full sync required
        P-->>R: Snapshot and offset
    end
    P-->>R: Live ordered mutations
    R-->>P: Acknowledge applied offset
```

## Transactions and memory

WATCH registrations are indexed by key and removed when the session ends, discards, or executes its transaction. `EXEC` executes its queued commands under the same lock as ordinary commands. The durability and replication record covers the resulting changes from the transaction as a single batch.

For a write that might exceed a limit, the engine keeps the previous value until it decides whether to accept the change. LRU or LFU selects victims before removing any. A rejected write restores the previous value and its expiry. See [operations](OPERATIONS.md) for the estimate and limit boundaries.
