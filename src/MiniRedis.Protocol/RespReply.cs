namespace MiniRedis.Protocol;

public abstract record RespReply
{
    private RespReply() { }

    public sealed record Simple(string Value) : RespReply;
    public sealed record Error(string Message) : RespReply;
    public sealed record Integer(long Value) : RespReply;
    public sealed record Bulk(byte[]? Value) : RespReply;
    public sealed record Array(IReadOnlyList<RespReply> Items) : RespReply;
    public sealed record NullArray : RespReply;
}
