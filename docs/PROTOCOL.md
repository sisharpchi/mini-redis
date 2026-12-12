# TCP and RESP2

TCP gives both programs an ordered stream of bytes. If the client writes eleven bytes in one call, the server may read five now and six later. The server needs framing rules to find the end of each command. The reader waits for missing bytes before handing a command to the database. [Redis protocol specification](https://redis.io/docs/latest/develop/reference/protocol-spec/)

## Frames and limits

| Marker | Example | Meaning |
| --- | --- | --- |
| `+` | `+PONG\r\n` | Simple string |
| `-` | `-ERR unknown command\r\n` | Error |
| `:` | `:42\r\n` | Integer |
| `$` | `$3\r\nAda\r\n` | Three-byte bulk string |
| `*` | `*1\r\n$4\r\nPING\r\n` | An array containing a bulk string |
| `$` / `*` | `$-1\r\n` / `*-1\r\n` | Null bulk string / null array |

The server accepts commands as nonempty arrays of non-null bulk strings. It also accepts a bare, case-insensitive `PING\r\n` for tools that benchmark that Redis request form. The full command fits within 1 MiB, has at most 1,024 arguments, and uses header lines of up to 256 bytes before CRLF. The reply reader also handles nested arrays. It bounds a frame at 16 MiB, a bulk reply at 1 MiB, each reply array at 100,000 items, and nesting at eight value levels including the root.

Transaction replies use arrays, including a null array when a watched key changed. A subscribed connection can receive acknowledgement and message arrays independent of request timing. The MiniRedis replica link uses the same codec with a larger bounded bulk payload for state records. See the [command specification](specification.md) for each reply shape.

## Follow SET name Ada

Run the [server](../README.md#run-it), then send the command from another terminal.

```powershell
dotnet run --project src/MiniRedis.Cli -- SET name Ada
```

The client encodes the terminal arguments as UTF-8 bytes. [RespWriter](../src/MiniRedis.Protocol/RespWriter.cs) sends this frame. Each `\r\n` represents the bytes `0D 0A`.

```text
*3\r\n$3\r\nSET\r\n$4\r\nname\r\n$3\r\nAda\r\n
```

| Bytes | How the reader interprets them |
| --- | --- |
| `*3\r\n` | Read a command array containing three arguments |
| `$3\r\nSET\r\n` | Read three payload bytes and then the required CRLF |
| `$4\r\nname\r\n` | Read a four-byte key |
| `$3\r\nAda\r\n` | Read a three-byte value |

Set breakpoints at `ReadCommandAsync` in [RespReader.cs](../src/MiniRedis.Protocol/RespReader.cs) and `Set` in [CommandProcessor.cs](../src/MiniRedis.Server/Commands/CommandProcessor.cs). The reader sees `'*'`, obtains the count, then loops over the three bulk strings. `ReadExactlyAsync` fills each argument's byte array across as many reads as needed. The command processor receives `arguments[0]` as `SET`, `arguments[1]` as the key, and `arguments[2]` as the value. The incremental codec replaced the PING-only reader from the first lesson in the project plan.

The keyspace stores the value, then the server writes `+OK\r\n`. A later `GET name` writes `$3\r\nAda\r\n`. `$-1\r\n` represents a missing string and `$0\r\n\r\n` represents a stored empty string. A bulk length is a **byte** count. A UTF-8 value containing only `é` occupies two payload bytes.

## The same command in the book's format

Chapter 4's `one_request` reads a four-byte little-endian body length before reading the body. By chapter 7, the body starts with a four-byte argument count, followed by four-byte byte lengths and raw argument bytes. The C/C++ example uses lowercase command names. Here is how `set name Ada` looks in that format.

```text
1a 00 00 00                 body length = 26
03 00 00 00                 three arguments
03 00 00 00 73 65 74        length 3, "set"
04 00 00 00 6e 61 6d 65     length 4, "name"
03 00 00 00 41 64 61        length 3, "Ada"
```

Chapter 9 adds tagged binary replies inside the length-prefixed response. A string uses a tag byte, a binary length, and payload bytes. A null reply uses just its tag in the body. The C# server uses RESP2 prefixes such as `+`, `$`, and `:`, and decimal lengths written as ASCII. For example, compare the book's header bytes `04 00 00 00` with the RESP2 prefix `$4\r\n`. [Book framing](https://build-your-own.org/redis/04_proto) · [Book serialization](https://build-your-own.org/redis/09_serialization)

### Read exactly four bytes in C++ and C#

The C++ example's `read_full` advances a pointer and subtracts the number of bytes already collected. A short read is normal. In this simplified POSIX example, EOF or a read error ends the attempt.

```cpp
#include <cstddef>
#include <unistd.h>

bool read_exactly(int fd, char* destination, std::size_t length)
{
    while (length != 0) {
        const auto consumed = ::read(fd, destination, length);
        if (consumed <= 0)
            return false;
        destination += consumed;
        length -= static_cast<std::size_t>(consumed);
    }
    return true;
}
```

In C#, the stream provides the loop. With the book's wire format you could then decode the integer using an explicit little-endian operation.

```csharp
using System.Buffers.Binary;

var header = new byte[4];
await stream.ReadExactlyAsync(header, cancellationToken);
uint bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
```

This C# comparison demonstrates the book format. In Mini Redis, `ReadNumberAsync` parses an ASCII length after reading a CRLF-terminated header, and `ReadBulkAsync` uses `ReadExactlyAsync` for the payload. If the peer closes halfway through a payload, `ReadExactlyAsync` throws and the server closes that connection.

## Try pipelining

Start the server on port 6379 and run this in PowerShell 7.4 or newer.

```powershell
$client = [System.Net.Sockets.TcpClient]::new('127.0.0.1', 6379)
try {
    $stream = $client.GetStream()
    $stream.ReadTimeout = 5000
    $ping = "*1`r`n" + '$4' + "`r`nPING`r`n"
    $requests = [System.Text.Encoding]::ASCII.GetBytes($ping + $ping)
    $stream.Write($requests, 0, $requests.Length)
    $replies = [byte[]]::new(14)
    $stream.ReadExactly($replies, 0, $replies.Length)
    [System.Text.Encoding]::ASCII.GetString($replies)
} finally {
    $client.Dispose()
}
```

The server replies with `+PONG` twice. You can split the first write into two calls by writing the first five bytes, then writing the rest. The two replies should stay the same. [Redis pipelining](https://redis.io/docs/latest/develop/using-commands/pipelining/)
