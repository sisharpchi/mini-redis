namespace MiniRedis.Server.Storage;

internal readonly record struct ScoredMember(byte[] Name, double Score)
{
    public int CompareTo(ScoredMember other)
    {
        var scoreOrder = Score.CompareTo(other.Score);
        return scoreOrder != 0 ? scoreOrder : Name.AsSpan().SequenceCompareTo(other.Name);
    }
}

internal sealed class SortedMembers
{
    private readonly Dictionary<byte[], double> scores = new(BinaryKeyComparer.Instance);
    private Node? root;

    public int Count => scores.Count;

    public bool Add(ScoredMember member)
    {
        var exists = scores.TryGetValue(member.Name, out var oldScore);
        if (exists && oldScore == member.Score)
            return false;

        if (exists)
            root = Remove(root, new ScoredMember(member.Name, oldScore));

        scores[member.Name] = member.Score;
        root = Insert(root, member);
        return !exists;
    }

    public bool Remove(byte[] name)
    {
        if (!scores.Remove(name, out var score))
            return false;
        root = Remove(root, new ScoredMember(name, score));
        return true;
    }

    public bool TryGetScore(byte[] name, out double score) => scores.TryGetValue(name, out score);

    public int LowerBoundRank(ScoredMember member)
    {
        var rank = 0;
        for (var node = root; node is not null;)
        {
            if (node.Member.CompareTo(member) < 0)
            {
                rank += Size(node.Left) + 1;
                node = node.Right;
            }
            else
            {
                node = node.Left;
            }
        }
        return rank;
    }

    public IEnumerable<ScoredMember> Range(int start, int end)
    {
        var path = new Stack<Node>();
        var rank = start;
        var node = root;
        while (node is not null)
        {
            var leftSize = Size(node.Left);
            if (rank <= leftSize)
            {
                path.Push(node);
                if (rank == leftSize)
                    break;
                node = node.Left;
            }
            else
            {
                rank -= leftSize + 1;
                node = node.Right;
            }
        }

        // Resume an in-order walk from the selected rank.
        for (var remaining = end - start + 1; remaining > 0 && path.TryPop(out var next); remaining--)
        {
            yield return next.Member;
            for (var child = next.Right; child is not null; child = child.Left)
                path.Push(child);
        }
    }

    private static Node Insert(Node? node, ScoredMember member)
    {
        if (node is null)
            return new Node(member);
        if (member.CompareTo(node.Member) < 0)
            node.Left = Insert(node.Left, member);
        else
            node.Right = Insert(node.Right, member);
        return Balance(node);
    }

    private static Node? Remove(Node? node, ScoredMember member)
    {
        if (node is null)
            return null;

        var order = member.CompareTo(node.Member);
        if (order < 0)
            node.Left = Remove(node.Left, member);
        else if (order > 0)
            node.Right = Remove(node.Right, member);
        else
        {
            if (node.Left is null)
                return node.Right;
            if (node.Right is null)
                return node.Left;

            var successor = node.Right;
            while (successor.Left is not null)
                successor = successor.Left;
            node.Member = successor.Member;
            node.Right = Remove(node.Right, successor.Member);
        }
        return Balance(node);
    }

    private static Node Balance(Node node)
    {
        Update(node);
        if (node.Left is { } left && Height(left) - Height(node.Right) > 1)
        {
            if (left.Right is { } inner && Height(inner) > Height(left.Left))
                left = RotateLeft(left, inner);
            return RotateRight(node, left);
        }
        if (node.Right is { } right && Height(right) - Height(node.Left) > 1)
        {
            if (right.Left is { } inner && Height(inner) > Height(right.Right))
                right = RotateRight(right, inner);
            return RotateLeft(node, right);
        }
        return node;
    }

    private static Node RotateLeft(Node root, Node pivot)
    {
        root.Right = pivot.Left;
        pivot.Left = root;
        Update(root);
        Update(pivot);
        return pivot;
    }

    private static Node RotateRight(Node root, Node pivot)
    {
        root.Left = pivot.Right;
        pivot.Right = root;
        Update(root);
        Update(pivot);
        return pivot;
    }

    private static void Update(Node node)
    {
        node.Height = 1 + Math.Max(Height(node.Left), Height(node.Right));
        node.Size = 1 + Size(node.Left) + Size(node.Right);
    }

    private static int Height(Node? node) => node?.Height ?? 0;

    private static int Size(Node? node) => node?.Size ?? 0;

    private sealed class Node(ScoredMember member)
    {
        public ScoredMember Member { get; set; } = member;
        public Node? Left { get; set; }
        public Node? Right { get; set; }
        public int Height { get; set; } = 1;
        public int Size { get; set; } = 1;
    }
}
