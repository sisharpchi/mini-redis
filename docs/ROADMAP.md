# MiniRedis roadmap

Maqsad — C# va .NET 10 orqali TCP, RESP2 va in-memory engine tuzilishini bosqichma-bosqich o‘rganish. Holatlar `MiniRedis.md` dagi dastlabki reja asosida, repodagi joriy kod va test natijalariga qarab yangilandi. [Arxitektura](ARCHITECTURE.md) · [Mahalliy tekshiruv](verification.md)

| Phase | Mavzu | Holat |
| --- | --- | --- |
| 01 | TCP Server + PING | Mahalliy TCP testlaridan o‘tdi |
| 02 | RESP2 Protocol | Codec va fragmented read testlaridan o‘tdi |
| 03 | Command Engine + String Storage | Rasmiy `redis-cli` bilan ham tekshirildi. |
| 04 | Expiration | Fake-clock testlaridan o‘tdi |
| 05 | Data Structures | Besh data type uchun mahalliy testlar o‘tdi |
| 06 | Concurrency + Atomicity | Serial engine, client limiti va shutdown testlari o‘tdi |
| 07 | Persistence | AOF, snapshot va majburiy restart tekshirildi. |
| 08 | Memory Management + Eviction | OOM, LRU va LFU tekshirildi. |
| 09 | Transactions + Atomic Commands | WATCH, MULTI, EXEC va DECR tekshirildi. |
| 10 | Pub/Sub | TCP fan-out va bounded queue tekshirildi. |
| 11 | Replication | Snapshot, backlog reconnect va read-only replica tekshirildi. |
| 12 | Performance | Loopback, BenchmarkDotNet va upstream workload ishlatildi. |
| 13 | Security + Reliability | AUTH, TLS, parser va resource limitlar tekshirildi. |
| 14 | Packaging + Release | Mahalliy 0.1.0 paketi. Hosted CI va remote release alohida bosqich. |

## Phase 01 — TCP server va PING

- [x] MR-01.01–03. Console server, loopback listener va har client uchun async session.
- [x] MR-01.04–06. To‘liq RESP2 frame orqali PING, PONG, malformed input va disconnect.
- [x] MR-01.07. Mahalliy build va TCP test. Testlar fragmented, repeated, pipelined va parallel PING holatlarini qamraydi.

`MiniRedis.md` dagi bitta faylli PING kodi birinchi dars uchun. Ishlaydigan kod [TcpServer](../src/MiniRedis.Server/Networking/TcpServer.cs) va [ClientConnection](../src/MiniRedis.Server/Networking/ClientConnection.cs) fayllarida.

## Phase 02 — RESP2

- [x] MR-02.01–03. Simple string, error, integer, bulk string, array, null bulk va null array. Uzunlik baytlarda.
- [x] MR-02.04–06. Binary payload, partial reads, pipelining, CRLF, overflow, truncation va codec limitlari.
- [x] MR-02.07. Deterministik short-read unit test va haqiqiy TCP integration test.

Server uchun request turi — bulk stringlardan iborat command array. Shared codec reply sifatida nested arraylarni ham o‘qiydi. [Wire format va limitlar](PROTOCOL.md)

## Phase 03 — Command engine va string storage

- [x] MR-03.01–04. Command name, arity, serial execution, binary-safe keys va asosiy string commandlar.
- [x] MR-03.05–06. `SET NX` va `XX`, unknown command va wrong arity.
- [x] MR-03.07. Rasmiy `redis-cli -2` Docker ichidagi MiniRedis bilan tekshirildi.

## Phase 04 — Expiration

- [x] MR-04.01–03. Injectable monotonic clock, `SET EX/PX`, `EXPIRE/PEXPIRE`, `TTL/PTTL`, `PERSIST`.
- [x] MR-04.04–06. Lazy lookup, bounded expiry sweep, overwrite va timeout tekshiruvi.
- [x] MR-04.07. Fake-clock testlar deadline, renewal va `-1`/ `-2` holatlarini tekshiradi.

## Phase 05 — Data structures

- [x] MR-05.01. Typed entries, `TYPE` va `WRONGTYPE`.
- [x] MR-05.02. `LPUSH`, `RPUSH`, `LPOP`, `RPOP`, `LRANGE`.
- [x] MR-05.03. `HSET`, `HGET`, `HDEL`, `HGETALL`.
- [x] MR-05.04. `SADD`, `SREM`, `SMEMBERS`, `SISMEMBER`.
- [x] MR-05.05–07. AVL sorted set, score tie-break, inclusive range, empty collection cleanup va command testlar.

[Qo‘llanadigan commandlar va farqlar](specification.md)

## Phase 06 — Concurrency va atomicity

- [x] MR-06.01–02. Command va sweep bitta lock orqali navbat bilan bajariladi.
- [x] MR-06.03–06. 64 client chegarasi, per-client reply tartibi, I/O timeout va graceful shutdown.
- [x] MR-06.07. Parallel `INCR`, client limiti va disconnect regressiya testlari.

## Phase 07 — Persistence

- [x] MR-07.01–03. AOF record, mutation order, uchta flush rejimi va truncated-tail replay.
- [x] MR-07.04–06. Version va checksum, snapshotni almashtirish, offset va `SAVE` compaction.
- [x] MR-07.07. Container majburiy to‘xtatilgandan keyin reloaded data tekshirildi. Fake-clock testi absolute TTL va checksum rejectionni ham tekshiradi.

## Phase 08 — Memory management va eviction

- [x] MR-08.01–03. Approximate memory accounting, `maxmemory`, noeviction va LRU siyosati.
- [x] MR-08.04–06. LFU decay, expiry bilan integratsiya va collection hajm limitlari.
- [x] MR-08.07. Memory-pressure testlari red etilgan yozuv, TTL va eviction tartibini tekshiradi.

## Phase 09 — Transactions va atomic commands

- [x] MR-09.01. `INCR`, `DECR`, overflow va underflow.
- [x] MR-09.02–05. `MULTI`, `EXEC`, `DISCARD`, `WATCH` va `UNWATCH` session state.
- [x] MR-09.06–07. Serial `EXEC`, queue-time abort, runtime error reply, WATCH conflict va expiration.

## Phase 10 — Pub/Sub

- [x] MR-10.01–04. Subscription registry, `SUBSCRIBE`, `UNSUBSCRIBE`, `PUBLISH` va RESP2 subscribed mode.
- [x] MR-10.05–07. Bounded outgoing queue, disconnect cleanup, slow-subscriber siyosati va ikki client fan-out testi.

## Phase 11 — Replication

- [x] MR-11.01–04. Primary/replica config, ordered stream, snapshot sync va offset backlog.
- [x] MR-11.05–07. ACK, lag, read-only replica va real TCP reconnect testi.

## Phase 12 — Performance

- [x] MR-12.01–03. Throughput, latency percentiles, allocations, BenchmarkDotNet va `redis-benchmark` workload.
- [x] MR-12.04–07. Buffered I/O, span-based parsing, depth-1/depth-16 pipeline taqqoslash va regressiya testlari. [O‘lchovlar](PERFORMANCE.md)

## Phase 13 — Security va reliability

- [x] MR-13.01–04. Loopback default, explicit bind, AUTH, environment secrets va TLS.
- [x] MR-13.05–07. Connection, request va I/O limitlari, parser fuzz testi, TLS validation va [operatsion threat model](OPERATIONS.md).

## Phase 14 — Packaging va release

- [x] MR-14.01–02. Non-root Docker image, port va storage config.
- [ ] MR-14.03. GitHub Actions workflow repoda bor. Hosted runner natijasi hali olinmagan.
- [x] MR-14.04–05. Mahalliy smoke/integration testlar, README, arxitektura va command compatibility hujjatlari.
- [x] MR-14.06–07. MIT, 0.1.0 ZIP, mahalliy Docker tag, changelog, lifecycle log va health probe.

Hosted GitHub Actions natijasi va remote tag/release publication repo egasining release jarayonida tekshiriladi.
