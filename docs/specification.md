# Command specification

The server accepts a RESP2 array of one or more bulk strings. The first bulk string is the command. The others are its arguments. Command names and supported options are case-insensitive. Keys, values, and member names preserve their exact bytes. [RESP2 specification](https://redis.io/docs/latest/develop/reference/protocol-spec/)

## Command reference

| Command | Reply and behavior |
| --- | --- |
| `PING [message]` | Simple string `PONG`, or the supplied message as a bulk string |
| `ECHO message` | Bulk string containing the supplied message |
| `SET key value [NX or XX] [EX seconds or PX milliseconds]` | `OK` on success. `NX` requires an absent key and `XX` requires a live key. A failed condition returns a null bulk string. A successful write replaces the entry and clears its previous TTL unless given a new deadline. |
| `GET key` | Bulk string, or a null bulk string if the key is missing. A sorted set produces `WRONGTYPE`. |
| `INCR key` | Signed 64-bit integer. A missing key starts at zero. Preserves an existing TTL. Only a successful increment writes a new value. |
| `DECR key` | Same rules as `INCR`, subtracting one and rejecting signed underflow. |
| `DEL key [key ...]` | Number of keys actually deleted. Repeated arguments can delete a given key once. |
| `EXISTS key [key ...]` | Number of supplied key arguments that exist. Repeated arguments count separately. |
| `TYPE key` | Simple string `string`, `list`, `hash`, `set`, `zset`, or `none` |
| `KEYS *` | Array of live keys in unspecified order. The literal pattern `*` is supported. |
| `EXPIRE key seconds` / `PEXPIRE key milliseconds` | `1` if a deadline was set or the key was deleted immediately. `0` if the key was missing. A non-positive duration deletes an existing key. |
| `TTL key` / `PTTL key` | TTL in seconds rounded to the nearest second, or remaining milliseconds. `-1` means a live key has no deadline and `-2` means the key is missing. |
| `PERSIST key` | `1` if a deadline was removed. `0` for a missing key or a live key without a deadline. |
| `LPUSH key item [item ...]` / `RPUSH key item [item ...]` | New list length. Pushes each item in argument order at the indicated end, so `LPUSH key a b` yields `[b, a]` on an empty list. |
| `LPOP key` / `RPOP key` | Removes and returns one element from the indicated end. A missing list returns a null bulk string. |
| `LRANGE key start stop` | Array of values over the inclusive rank range. Negative indexes count from the end. A missing list returns an empty array. |
| `HSET key field value [field value ...]` | Number of newly added fields. Repeated fields update the value in argument order. |
| `HGET key field` | Bulk string, or a null bulk string if the key or field is missing. |
| `HDEL key field [field ...]` | Number of removed fields. Repeated arguments count only if they remove a field. |
| `HGETALL key` | Alternating field and value bulk strings in unspecified order. A missing hash returns an empty array. |
| `SADD key member [member ...]` / `SREM key member [member ...]` | Number of members added or removed. Membership uses byte equality. |
| `SMEMBERS key` | Array of members in unspecified order, empty for a missing set. |
| `SISMEMBER key member` | Integer `1` for a member, or `0` for an absent member or set. |
| `ZADD key score member [score member ...]` | Number of newly added members. Updates existing scores. Validates every score before changing the set. |
| `ZREM key member [member ...]` | Number of removed members. Removing the final member removes its key and any deadline. |
| `ZCARD key` | Number of members, or zero for a missing key |
| `ZSCORE key member` | Bulk string with the score, or a null bulk string if the key or member is missing |
| `ZRANK key member` | Zero-based ascending rank, or a null bulk string if the key or member is missing |
| `ZRANGE key start stop [WITHSCORES]` | Array over the inclusive rank range. Negative ranks count from the end. `WITHSCORES` returns alternating member and score bulk strings. |
| `ZQUERY key score member offset limit` | Book-inspired extension. Seek the first pair at or after `(score, member)` and move by a signed rank offset. Return up to `limit` pairs as alternating member and score bulk strings. A missing starting pair, an offset outside the set, or a non-positive limit yields an empty array. |

## Connection and administration commands

| Command | Reply and behavior |
| --- | --- |
| `AUTH [default] password` | `OK` on success when a password is configured. Access is scoped to the connection. |
| `HELLO 2` / `CLIENT SETINFO property value` | RESP2 negotiation metadata or `OK` for compatible client initialization. |
| `WATCH key [key ...]` / `UNWATCH` | Register or clear watches on the connection. A key change or expiry invalidates its watcher. |
| `MULTI` / `DISCARD` | Begin or cancel a connection's transaction. Commands accepted in `MULTI` return `QUEUED`. |
| `EXEC` | Array of ordered replies. Null array on a WATCH conflict, or `EXECABORT` after a queue-time error. |
| `SUBSCRIBE channel [channel ...]` / `UNSUBSCRIBE [channel ...]` | One acknowledgement array per channel. Subscribed connections accept subscription changes and `PING`. |
| `PUBLISH channel message` | Number of subscribers whose bounded queues accepted the message. |
| `INFO [section]` | Bulk string with role, replication status, and estimated keyspace memory. The section argument is accepted for client compatibility. |
| `CONFIG GET save` / `CONFIG GET appendonly` | Read-only status used by `redis-benchmark`. Reports the disabled scheduled snapshot policy and whether AOF is enabled. |
| `SAVE` | Writes a durable snapshot and compacts the AOF if a data directory is configured. |
| `MR.SYNC epoch offset` | Internal MiniRedis replication request. Available on an opted-in primary. |

Collection commands return `WRONGTYPE` for a live key of the wrong type. They keep the existing TTL while updating a collection and remove the entry when its last item is removed. Sorted sets order by score first and by member bytes on a tie. Scores accept finite floating-point values, `inf`, `+inf`, and `-inf`. Rank and duration inputs are base-10 signed integers. A live key may report a TTL of zero seconds near expiration because of rounding. See [CommandProcessor](../src/MiniRedis.Server/Commands/CommandProcessor.cs) and [CollectionCommands](../src/MiniRedis.Server/Commands/CollectionCommands.cs).

## Compatibility

| Area | Current behavior |
| --- | --- |
| Connection and framing | RESP2 array-of-bulk commands, bare inline `PING`, and a small client handshake subset. |
| String options | `SET` supports `NX`, `XX`, `EX`, and `PX`. The rest of Redis's `SET` options are outside this subset. |
| List pop | `LPOP` and `RPOP` support single-item replies. |
| Sorted ranges | Rank-based `ZRANGE` with optional `WITHSCORES`. `ZQUERY` is a book-inspired extension. |
| Deployment | One keyspace with optional MiniRedis persistence and replication. See the [operations guide](OPERATIONS.md) for format and compatibility boundaries. |

Compare upstream command options in the [Redis command reference](https://redis.io/docs/latest/commands/).

## Errors and limits

| Condition | Behavior |
| --- | --- |
| Unknown command or invalid arguments | RESP error reply. The connection remains open. |
| Invalid framing, including unexpected markers, bad lengths, and oversized requests | The server attempts to send a protocol error and closes the affected connection. |
| Peer disconnects during a request | Incomplete commands are discarded. |
| Connection idle or exchange stalls | The I/O deadline cancels the connection after 60 seconds. |
| 64 active clients | The accept loop waits for a handler to finish. The OS manages queued connections. |
| Request size | Up to 1 MiB including framing, 1,024 arguments, and 256 bytes per header line before CRLF. |

The CLI connects to loopback, sends one command, and prints one reply. It shows a null bulk string as `(nil)`. It displays non-null bulk strings as quoted UTF-8 text, arrays using brackets, and Redis errors on standard error with exit code 1. Invalid CLI arguments return exit code 2.

## Acceptance examples

- Given a missing key, when a client runs `GET absent`, the server shall send `$-1\r\n`. Given a key holding an empty string, it shall send `$0\r\n\r\n`.
- When two complete requests arrive in one write, the server shall send one reply per command in request order.
- When a key is due, the next lookup shall treat it as missing even if the background sweep has yet to run.
- When two clients increment the same counter, the final value shall equal the number of successful increments, assuming it started at zero.
- When a `ZADD` request contains a bad score, the server shall reject it before applying any member updates.
