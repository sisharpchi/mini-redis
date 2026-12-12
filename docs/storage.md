# Storage and algorithms

The [keyspace](../src/MiniRedis.Server/Storage/Keyspace.cs) sees three pieces of information for a key. There are the key bytes, a typed value, and an optional deadline. The hash table locates the entry. The heap finds the next expiry. A sorted-set entry owns its own member indexes.

## Hash table

Open [HashTable.cs](../src/MiniRedis.Server/Storage/HashTable.cs) and start at `Get`.

1. Hash the input bytes to an integer with [BinaryKeyComparer](../src/MiniRedis.Server/Storage/BinaryKeyComparer.cs).
2. Pick a bucket using `hash & (bucketCount - 1)`. This works because bucket counts are powers of two.
3. Walk that bucket's linked chain. Compare the saved hash first, then compare the actual bytes.

For eight buckets, the mask is seven. The made-up hashes 10 and 18 both select bucket 2, so their nodes share one chain. A lookup must compare key bytes to tell the nodes apart. If a third node is at the front, deletion in the middle changes the previous node's `Next` reference.

The table starts with eight buckets. The ninth distinct key starts a resize to sixteen buckets. New inserts go into the new array. Each lookup, insert, or remove does up to eight migration steps. A step either moves one node or advances past one empty bucket. A lookup can find a key in either array while migration is in progress.

In the book, `h_lookup` returns the address of the pointer that leads to the matching node. Writing through that pointer unlinks a node whether it lives at the head of a bucket or in the middle. Here, `RemoveFrom` keeps a `previous` reference and handles those two cases directly. [Book hash table implementation](https://build-your-own.org/redis/08b_hashtables_impl)

**Try it.** In an empty server, set a breakpoint in `HashTable.Add` where it assigns `oldBuckets = buckets`. Insert nine different keys. On the next `GET`, step through `RehashStep`. Watch the selected bucket head change and find the moved node in the new array.

## Lists, hashes, and sets

Open [CollectionCommands.cs](../src/MiniRedis.Server/Commands/CollectionCommands.cs). Write commands perform the following steps inside the same lock as string commands.

| Type | Structure | Try it |
| --- | --- | --- |
| List | A linked chain with a head and a tail | `LPUSH queue b a` then `LRANGE queue 0 -1` returns `["a", "b"]`. |
| Hash | A dictionary that maps field bytes to values | `HSET profile name Ada` then `HGET profile name` returns `"Ada"`. |
| Set | A hash set that keeps one copy of each member | `SADD tags tcp tcp resp` returns 2 because two distinct members were added. |

Use the [CLI invocation](../README.md#run-it) before each command. A collection operation changes the contained data while leaving the entry's deadline in place. Removing its last item calls `Keyspace.Delete`, which also clears the heap slot.

## Sorted set

Open [SortedMembers.cs](../src/MiniRedis.Server/Storage/SortedMembers.cs). It keeps two indexes for the same data.

| Index | What it answers |
| --- | --- |
| Dictionary from member bytes to score | What score does this member have? Does it already exist? |
| AVL tree ordered by score, then member bytes | Which members come first? What is this member's rank? |

For scores `5 grace`, `10 alan`, and `10 ada`, ascending order is `grace, ada, alan`. At equal scores, compare member bytes from left to right. Changing Alan to score 4 removes `(10, alan)` from the tree and inserts `(4, alan)`.

Each node stores its height and subtree size. The height tells the tree when a subtree leans too far. Inserting increasing scores 1, 2, and 3 creates the first shape below. A left rotation promotes 2 and restores balance. The order stays 1, 2, 3.

```text
1             2
 \           / \
  2    ->   1   3
   \
    3
```

After each rotation, update the old root and then the new root. The subtree size makes rank possible. If the search moves to the right, all nodes in the left subtree and the current node come before the target. Add their count and continue right. Rank-based ranges find the start the same way, then use a stack to walk the remaining nodes in order.

**Try it.** Start with an empty `leaderboard` and send the following commands.

```powershell
dotnet run --project src/MiniRedis.Cli -- ZADD leaderboard 10 alan 10 ada 5 grace
dotnet run --project src/MiniRedis.Cli -- ZRANGE leaderboard 0 -1 WITHSCORES
dotnet run --project src/MiniRedis.Cli -- ZRANK leaderboard ada
dotnet run --project src/MiniRedis.Cli -- ZADD leaderboard 4 alan
dotnet run --project src/MiniRedis.Cli -- ZRANGE leaderboard 0 -1
```

The first range yields `["grace", "5", "ada", "10", "alan", "10"]`, then Ada’s rank is `1`. The update returns `0` because Alan already existed. The final range yields `["alan", "grace", "ada"]`. The book also pairs a hash table with an AVL tree and links the two indexes inside each C++ member allocation. [Book AVL tree](https://build-your-own.org/redis/10_avltree) · [Book sorted set](https://build-your-own.org/redis/11_sortedset)

## Expiration

If elapsed time is 500 ms when a client issues `SET session online PX 200`, the key's deadline is 700 ms. At 699 ms the key is still visible. At 700 ms a lookup removes it and returns missing. A monotonic clock keeps these deadlines tied to elapsed time even when the wall clock changes.

The [expiration heap](../src/MiniRedis.Server/Storage/ExpirationHeap.cs) is a list of entries with the earliest deadline at index zero. For entry index `i`, the children are at `2i + 1` and `2i + 2`. Every parent is due at or before its children. Only the root has to be globally first.

An entry stores its current heap index. Advancing its deadline may move it up. Delaying its deadline may move it down. To remove an arbitrary entry, swap it with the last entry, remove the last array slot, then restore order from the swapped position. Each swap updates both index fields. Adding, updating, or deleting a deadline costs O(log N) heap work.

The server checks the heap every 100 ms and takes at most 128 due keys per sweep. A lookup still checks its own key's deadline on each read. Removing an entry unlinks it from both the hash table and the heap so a stale timer cannot later delete a replacement string.

**Try it.** Run these commands in one terminal while the server runs in another.

```powershell
dotnet run --project src/MiniRedis.Cli -- SET session online EX 5
dotnet run --project src/MiniRedis.Cli -- PTTL session
Start-Sleep -Seconds 5
dotnet run --project src/MiniRedis.Cli -- GET session
dotnet run --project src/MiniRedis.Cli -- TTL session
```

After the wait, `GET` shows `(nil)` and `TTL` shows `-2`. Repeat with a fresh key and issue `PERSIST session` before the deadline. The key then returns `-1` for TTL. [Book heap chapter](https://build-your-own.org/redis/13_heap) · [Redis key expiration](https://redis.io/docs/latest/develop/using-commands/keyspace/)
