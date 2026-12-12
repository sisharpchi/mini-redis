# Read the C/C++ source alongside C#

These notes follow the supplied `src.tgz`. Paths starting with `redis/` are entries in that archive. To read one on Windows without extracting it, use PowerShell.

```powershell
tar -xOf "$env:USERPROFILE/Downloads/src.tgz" redis/04/04_server.cpp
```

The archive provides snapshots at several chapters. Open the snapshot for the concept you want to learn first. Chapter 14 includes the earlier networking and storage work. [Book and source download](https://build-your-own.org/redis/)

## Chapter map

| Chapter | Archive file and what to read | C# counterpart |
| --- | --- | --- |
| 1–3. Sockets and TCP | `redis/03/03_server.cpp` calls `socket`, `bind`, `listen`, `accept`, and `do_something`. `redis/03/03_client.cpp` connects and exchanges bytes. | [Server Main](../src/MiniRedis.Server/Program.cs) creates and starts a listener. [RedisCli](../src/MiniRedis.Cli/RedisCli.cs) connects and exchanges bytes through a stream. |
| 4. Request framing | In `redis/04/04_server.cpp`, `one_request` uses `read_full` and `write_all` for the body length and payload. | [RespReader](../src/MiniRedis.Protocol/RespReader.cs) reads headers and exact payload lengths. [The wire lesson](PROTOCOL.md) shows both formats. |
| 5–6. Concurrent I/O | `redis/06/06_server.cpp` keeps incoming and outgoing buffers. Follow `handle_read`, `try_one_request`, `handle_write`, and the `poll()` loop. | [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs) keeps the read/execute/write sequence per connection and awaits socket I/O. |
| 7. Key-value commands | `redis/07/07_server.cpp` uses `parse_req` to turn bytes into a vector of arguments. `do_request` chooses the store operation. | [CommandProcessor](../src/MiniRedis.Server/Commands/CommandProcessor.cs) receives an array of byte arrays. `Dispatch` checks arity and calls the command. |
| 8. Resizing a hash table | `redis/08/hashtable.cpp` links nodes into buckets, finds the incoming pointer via `h_lookup`, and moves nodes with `hm_help_rehashing`. | [HashTable](../src/MiniRedis.Server/Storage/HashTable.cs) uses managed node references and incrementally moves nodes between two bucket arrays. |
| 9. Serializing replies | `redis/09/09_server.cpp` adds binary reply tags. Read `out_nil`, `out_str`, `out_int`, and `out_arr`. | [RespReply](../src/MiniRedis.Protocol/RespReply.cs) holds the selected reply type. [RespWriter](../src/MiniRedis.Protocol/RespWriter.cs) writes RESP2 bytes. |
| 10. AVL trees | `redis/10/avl.cpp` updates height and subtree count, rotates nodes, and fixes the path to the root. | [SortedMembers](../src/MiniRedis.Server/Storage/SortedMembers.cs) recomputes height and size in `Update`. `Insert` and `Remove` rebalance as recursion returns. |
| 11. Sorted sets | `redis/11/zset.cpp` indexes a member by name and by `(score, name)`. Read `zset_insert`, `zset_update`, `zset_seekge`, and `znode_offset`. | [SortedMembers](../src/MiniRedis.Server/Storage/SortedMembers.cs) uses a dictionary plus AVL tree. `LowerBoundRank` finds the starting rank and `Range` walks it forward. |
| 12. Timers | `redis/12/12_server.cpp` maintains an idle list. `next_timer_ms` supplies a timeout to `poll()`. | [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs) arms a cancellation deadline for each exchange. |
| 13. TTL and heaps | `redis/13/heap.cpp` repairs heap order and updates an index through a pointer. `redis/13/13_server.cpp` connects deadlines to entries. | [ExpirationHeap](../src/MiniRedis.Server/Storage/ExpirationHeap.cs) stores references to entries. `Swap` updates both index fields. [Keyspace](../src/MiniRedis.Server/Storage/Keyspace.cs) removes expired keys. |
| 14. Thread pool | `redis/14/thread_pool.cpp` waits for work on a condition variable. In `redis/14/14_server.cpp`, `entry_del` queues destruction of large sorted sets after unlinking them. | The [server](../src/MiniRedis.Server/Networking/TcpServer.cs) schedules socket handlers on the .NET thread pool. [Keyspace.Delete](../src/MiniRedis.Server/Storage/Keyspace.cs) removes the live references and the garbage collector later reclaims unreachable objects. |

## Compare the behavior

| Topic | Book snapshot in chapter 14 | Mini Redis |
| --- | --- | --- |
| Wire format | Little-endian binary lengths and tagged binary replies | RESP2 arrays, bulk strings, and text-prefixed reply types |
| Listener | POSIX IPv4 socket on port 1234 | .NET listener on loopback, port 6379 by default |
| `SET` | Returns nil, updates string entries in place, and reports an error if the key is a sorted set | Returns `OK`, replaces keys of either type, and clears old TTLs unless given a new expiry |
| `KEYS` | A command with no arguments | `KEYS *` |
| `PEXPIRE` | A negative duration clears the deadline | A non-positive duration deletes the key. `PERSIST` clears a deadline. |
| `ZQUERY` | The output loop advances its limit counter by two for each emitted member/score pair | `limit` counts pairs. `limit = 2` can return four array elements. |
| `ZSCORE` | Writes a binary double | Writes the score as an RESP2 bulk string |

## Translate the language concepts

| In the book | What to read in the C# code |
| --- | --- |
| An `int fd` is a file descriptor for a socket | A `TcpClient` wraps the accepted socket, and `NetworkStream` reads and writes its bytes. `using` disposes the socket through the client. |
| A `char*` points to payload bytes and `len` tells you how much to read | `byte[]` carries the bytes and their length. `AsSpan()` lets the code compare the bytes without copying. |
| `std::vector<std::string>` holds command arguments | `byte[][]` holds one byte array per argument. A `string` is used only where text is needed, such as the dispatch name. |
| `malloc/free` and `new/delete` control object lifetime | Managed entries and tree nodes become collectible after their references are removed. Sockets still have to be disposed. |
| A function returns a new AVL root after a rotation | C# recursion does the same. The caller assigns the returned node to its child field or the tree root. |
| A POSIX call can return `EAGAIN` so the event loop retries when ready | A pending `await` yields the async handler until .NET completes the read or write. `ValueTask` also allows operations already satisfied by a buffer to finish immediately. |
| A tagged enum tells the C++ serializer which payload comes next | C# uses reply records such as `RespReply.Bulk`. The writer switches on the record type and uses its payload. |

For a runnable C++ comparison, [book-frame.cpp](examples/book-frame.cpp) writes the chapter 7 request format for `set name Ada`. It prints bytes locally and has no socket dependency. From the repository root, compile it in a Visual Studio Developer Command Prompt.

```text
cl /nologo /EHsc /std:c++17 docs\examples\book-frame.cpp /Fo:"%TEMP%\mini-redis-book-frame.obj" /Fe:"%TEMP%\mini-redis-book-frame.exe"
"%TEMP%\mini-redis-book-frame.exe"
```

Read `append_u32_le` first. It emits the low byte, then the next byte, until it has written exactly four. Compare its output with the [book bytes](PROTOCOL.md#the-same-command-in-the-books-format) and the live RESP2 `SET` request.
