# Learn Mini Redis

Mini Redis is a small in-memory server written in C# on .NET 10. Follow one command from the terminal to the socket, through the parser, into a data structure, and back to the client. Each lesson points to the code you can run and debug.

| Start here | What you will learn |
| --- | --- |
| [Build it in stages](build-it.md) | What to write first, what to try after each change, and where to set breakpoints |
| [Architecture](ARCHITECTURE.md) | How the programs, connections, command lock, keyspace, and background timer fit together |
| [Roadmap](ROADMAP.md) | All fourteen phases and the evidence for their current status |
| [TCP and RESP2](PROTOCOL.md) | How to read a command from bytes, handle partial reads, and compare the two wire formats |
| [Storage and algorithms](storage.md) | How the hash table, AVL tree, and expiration heap work with small examples |
| [Command specification](specification.md) | Supported commands, inputs, outputs, errors, and project limits |
| [Operations](OPERATIONS.md) | Run persistence, transactions, Pub/Sub, replication, TLS, and Docker |
| [Performance](PERFORMANCE.md) | Reproduce TCP and allocation measurements |
| [C/C++ source map](book-notes.md) | Which function to open in the book’s archive and where to find its C# counterpart |
| [Review and verification](verification.md) | What changed in the review and how to rerun the checks |

For a first session, open [MiniRedis.slnx](../MiniRedis.slnx) in Visual Studio and set `MiniRedis.Server` as the startup project. Open `RespReader.cs`, place the cursor at the start of `ReadCommandAsync`, and press F9 to set a breakpoint. Press F5 to start the server. Run `SET name Ada` from a separate terminal as shown in the [protocol lesson](PROTOCOL.md#follow-set-name-ada), then use F10 to step through the reader. Continue with [the build stages](build-it.md).
