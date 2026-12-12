# Build it in stages

Use this page to rebuild the server in small steps or to read the finished solution in the same order. Run one check before adding the next idea. The file links point to the finished code so you can compare your version at each step.

## 1. Make two programs talk

Start with a server console project and a client console project. In the server, create a `TcpListener` on `IPAddress.Loopback` and call `Start`. Accept a `TcpClient`, get its stream, and read and write a few bytes. In the client, connect to the same port and use its stream. Dispose each accepted client after the exchange. Compare [server startup](../src/MiniRedis.Server/Program.cs) with [CLI connection setup](../src/MiniRedis.Cli/RedisCli.cs).

For a first working version, give the client a fixed three-byte message such as `hey`. Have the server fill a three-byte buffer with `ReadExactlyAsync` and reply with those bytes. Confirm the client prints `hey`, then move to variable-length messages.

## 2. Give messages a shape

Create a project both programs can reference. Write the RESP2 reader in this order.

1. Read a line up to CRLF and reject invalid line endings.
2. Read `*<count>\r\n` at the beginning of a command.
3. For each argument, read `$<length>\r\n`, fill a byte array of that length, then consume the trailing CRLF.
4. Start reply writing with a simple string. Add other reply types as the commands need them.

Start with `PING` and confirm the reply is `+PONG\r\n`. Then send two commands through the same connection. Keep a reader per connection so bytes already received can serve the next command. [Reader](../src/MiniRedis.Protocol/RespReader.cs) · [Writer](../src/MiniRedis.Protocol/RespWriter.cs) · [Wire exercise](PROTOCOL.md#try-pipelining)

## 3. Serve more than one client

Put the read/execute/write sequence in its own async method. The listener starts one handler for each accepted connection, then goes back to accepting. Keep the loop within each handler so replies keep the order in which commands arrived. Follow [TcpServer](../src/MiniRedis.Server/Networking/TcpServer.cs) and [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs).

Send part of a command from one socket and leave it open. Confirm a second client receives `PONG`. Finish the first command and confirm it receives its reply. In the finished code, the shutdown token also wakes up any handler waiting for bytes.

## 4. Store a value and find it again

Start the first keyspace with a dictionary and write `SET`, `GET`, and `DEL`. Store key and value bytes. In C#, `byte[]` needs a comparer for content equality if it is used as a dictionary key. Verify `GET` with an equal key from a different request. Make commands atomic by taking one lock around each command's storage work.

Then replace the dictionary at the top level with the [chapter 8 hash table](../src/MiniRedis.Server/Storage/HashTable.cs). Write bucket selection and one linked chain first. Add the second bucket array and incremental rehashing after insertion, lookup, and deletion work. [Hash table exercise](storage.md#hash-table)

## 5. Build collections and ordered sets

Implement a list as a linked list, a hash as a dictionary keyed by field bytes, and a set as a hash set of member bytes. Add one command that changes each type and one that reads it. Check the stored type before editing, preserve its TTL during in-place updates, and delete the key when the last item goes away. [Collection commands](../src/MiniRedis.Server/Commands/CollectionCommands.cs)

Keep a map from member bytes to score so you can find a member quickly. Add a tree that sorts by `(score, member bytes)`. Start with insertion and in-order traversal. With that working, record height and rotate the tree so it stays balanced. Record subtree size to let a search skip whole subtrees when finding a rank.

Build `ZADD` and `ZSCORE` first, then add `ZREM`, `ZRANK`, and `ZRANGE`. When a score changes, remove the old pair and insert the new pair. Try inserting three members in increasing score order and step through the first rotation. [AVL tree and sorted-set exercise](storage.md#sorted-set)

## 6. Make keys expire

Store a deadline in elapsed milliseconds. When reading a key, compare its deadline with the current time and remove it if it is due. That enforces the TTL even when no timer has run yet.

Add a min-heap for deadlines. Start with insertion and removing the root. Then let a key remember its array index so you can update the deadline, remove it with `PERSIST`, or cancel it during `DEL`. Add a periodic task to remove due keys clients never read again. [Expiration exercise](storage.md#expiration)

## 7. Check the whole path

Read [the command table](specification.md#command-reference) and try one success and one error path for each group. Run the automated checks and step into the one for the concept you are learning. The tests use raw wire bytes for framing and a controllable clock for TTL, so you can see expected behavior without relying on inspection alone. [Verification commands](verification.md)
