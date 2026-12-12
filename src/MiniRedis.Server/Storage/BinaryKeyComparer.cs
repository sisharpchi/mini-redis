namespace MiniRedis.Server.Storage;

internal sealed class BinaryKeyComparer : IEqualityComparer<byte[]>
{
    public static BinaryKeyComparer Instance { get; } = new();

    public bool Equals(byte[]? left, byte[]? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null && left.AsSpan().SequenceEqual(right));

    public int GetHashCode(byte[] key)
    {
        var hash = new HashCode();
        hash.AddBytes(key);
        return hash.ToHashCode();
    }
}
