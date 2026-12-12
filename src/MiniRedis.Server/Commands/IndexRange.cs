namespace MiniRedis.Server.Commands;

internal readonly record struct IndexRange(int Start, int Stop)
{
    public static IndexRange? FromRedis(long start, long stop, int count)
    {
        var first = Math.Max(0, start < 0 ? count + start : start);
        var last = Math.Min(count - 1, stop < 0 ? count + stop : stop);
        return first <= last ? new IndexRange((int)first, (int)last) : null;
    }
}
