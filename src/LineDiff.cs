namespace MyIDE;

internal static class LineDiff
{
    // Above this many differing lines the search is abandoned; its memory grows with the square of that number.
    private const int MaxDistance = 4000;

    // Index pairs of the lines that two texts have in common, in order (Myers' shortest edit script).
    // When the texts differ too much, only the common start and end are matched.
    public static List<(int Left, int Right)> Match(string[] left, string[] right)
    {
        var matches = new List<(int, int)>();
        var prefix = 0;
        while (prefix < left.Length && prefix < right.Length && left[prefix] == right[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < left.Length - prefix && suffix < right.Length - prefix &&
               left[^(suffix + 1)] == right[^(suffix + 1)])
            suffix++;
        for (var index = 0; index < prefix; index++)
            matches.Add((index, index));

        // Lines become numbers so the inner loop compares integers instead of strings.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var a = Number(left.AsSpan(prefix, left.Length - prefix - suffix));
        var b = Number(right.AsSpan(prefix, right.Length - prefix - suffix));
        var middle = MatchMiddle(a, b);
        for (var index = middle.Count - 1; index >= 0; index--)
            matches.Add((middle[index].Left + prefix, middle[index].Right + prefix));

        for (var index = suffix; index > 0; index--)
            matches.Add((left.Length - index, right.Length - index));
        return matches;

        int[] Number(ReadOnlySpan<string> lines)
        {
            var numbers = new int[lines.Length];
            for (var index = 0; index < lines.Length; index++)
            {
                if (!ids.TryGetValue(lines[index], out var id))
                    ids.Add(lines[index], id = ids.Count);
                numbers[index] = id;
            }
            return numbers;
        }
    }

    // Returns the matches from last to first.
    private static List<(int Left, int Right)> MatchMiddle(int[] a, int[] b)
    {
        var matches = new List<(int, int)>();
        int n = a.Length, m = b.Length;
        if (n == 0 || m == 0)
            return matches;

        var max = n + m;
        // One spare slot on each side: step d reads the diagonals -d-1 and d+1, and d can reach max.
        var furthest = new int[2 * max + 3];
        var zero = max + 1;
        // trace[d] holds diagonals -d-1..d+1 as they were before step d.
        var trace = new List<int[]>();
        var distance = -1;
        for (var d = 0; d <= Math.Min(max, MaxDistance) && distance < 0; d++)
        {
            trace.Add(furthest.AsSpan(zero - d - 1, 2 * d + 3).ToArray());
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && furthest[zero + k - 1] < furthest[zero + k + 1])
                    ? furthest[zero + k + 1] : furthest[zero + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[x] == b[y])
                {
                    x++;
                    y++;
                }
                furthest[zero + k] = x;
                if (x >= n && y >= m)
                {
                    distance = d;
                    break;
                }
            }
        }
        if (distance < 0)
            return matches;

        int endX = n, endY = m;
        for (var d = distance; d > 0; d--)
        {
            var before = trace[d];
            var k = endX - endY;
            var previousK = k == -d || (k != d && before[k - 1 + d + 1] < before[k + 1 + d + 1]) ? k + 1 : k - 1;
            var previousX = before[previousK + d + 1];
            var previousY = previousX - previousK;
            while (endX > previousX && endY > previousY)
                matches.Add((--endX, --endY));
            endX = previousX;
            endY = previousY;
        }
        while (endX > 0 && endY > 0)
            matches.Add((--endX, --endY));
        return matches;
    }
}
