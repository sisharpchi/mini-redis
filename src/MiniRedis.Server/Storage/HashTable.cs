namespace MiniRedis.Server.Storage;

internal sealed class HashTable<T> where T : class
{
    private const int RehashWorkPerOperation = 8;
    private Node?[] buckets = new Node?[8];
    private Node?[]? oldBuckets;
    private int nextBucket;
    private int count;

    public T? Get(byte[] key)
    {
        RehashStep();
        var hash = BinaryKeyComparer.Instance.GetHashCode(key);
        return Find(buckets, key, hash)?.Value
            ?? (oldBuckets is null ? null : Find(oldBuckets, key, hash)?.Value);
    }

    // The store checks that the key is absent before adding it.
    public void Add(byte[] key, T value)
    {
        RehashStep();
        if (oldBuckets is null && count == buckets.Length)
        {
            oldBuckets = buckets;
            buckets = new Node?[buckets.Length * 2];
            nextBucket = 0;
        }

        Insert(buckets, new Node(key, BinaryKeyComparer.Instance.GetHashCode(key), value));
        count++;
    }

    public bool Remove(byte[] key)
    {
        RehashStep();
        var hash = BinaryKeyComparer.Instance.GetHashCode(key);
        if (!RemoveFrom(buckets, key, hash)
            && (oldBuckets is null || !RemoveFrom(oldBuckets, key, hash)))
            return false;

        count--;
        return true;
    }

    public IEnumerable<T> Values()
    {
        foreach (var value in Enumerate(buckets))
            yield return value;
        if (oldBuckets is not null)
        {
            foreach (var value in Enumerate(oldBuckets))
                yield return value;
        }
    }

    private void RehashStep()
    {
        if (oldBuckets is null)
            return;

        // Count empty buckets as work too, so sparse tables still migrate in bounded steps.
        for (var work = 0; work < RehashWorkPerOperation; work++)
        {
            var node = oldBuckets[nextBucket];
            if (node is not null)
            {
                oldBuckets[nextBucket] = node.Next;
                Insert(buckets, node);
            }
            else if (++nextBucket == oldBuckets.Length)
            {
                oldBuckets = null;
                return;
            }
        }
    }

    private static IEnumerable<T> Enumerate(Node?[] table)
    {
        foreach (var head in table)
        {
            for (var node = head; node is not null; node = node.Next)
                yield return node.Value;
        }
    }

    private static Node? Find(Node?[] table, byte[] key, int hash)
    {
        for (var node = table[Bucket(hash, table.Length)]; node is not null; node = node.Next)
        {
            if (node.Matches(key, hash))
                return node;
        }
        return null;
    }

    private static void Insert(Node?[] table, Node node)
    {
        var index = Bucket(node.Hash, table.Length);
        node.Next = table[index];
        table[index] = node;
    }

    private static bool RemoveFrom(Node?[] table, byte[] key, int hash)
    {
        var index = Bucket(hash, table.Length);
        Node? previous = null;
        for (var node = table[index]; node is not null; node = node.Next)
        {
            if (node.Matches(key, hash))
            {
                if (previous is null)
                    table[index] = node.Next;
                else
                    previous.Next = node.Next;
                return true;
            }
            previous = node;
        }
        return false;
    }

    private static int Bucket(int hash, int length) => hash & (length - 1);

    private sealed class Node(byte[] key, int hash, T value)
    {
        public int Hash { get; } = hash;
        public T Value { get; } = value;
        public Node? Next { get; set; }

        public bool Matches(byte[] candidate, int candidateHash) =>
            Hash == candidateHash && BinaryKeyComparer.Instance.Equals(key, candidate);
    }
}
