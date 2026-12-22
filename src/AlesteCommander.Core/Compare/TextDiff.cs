namespace AlesteCommander.Core.Compare;

/// <summary>A stretch that is different: so many items of the left side stand where the right side has others. One count may be 0.</summary>
public readonly record struct DiffBlock(int Left, int LeftCount, int Right, int RightCount);

/// <summary>Finds the differences of two sequences, such as the lines of two files or the characters of two lines.</summary>
public static class TextDiff
{
    /// <summary>Steps that the exact search may take for one stretch. What is more different than that counts as replaced.</summary>
    private const int MaxEdits = 2000;

    public static List<DiffBlock> Compare<T>(IReadOnlyList<T> left, IReadOnlyList<T> right, IEqualityComparer<T> comparer, CancellationToken ct = default) where T : notnull
    {
        // Equal items get equal numbers, which makes every further comparison cheap.
        var numbers = new Dictionary<T, int>(comparer);
        int[] a = Number(left), b = Number(right);
        var blocks = new List<DiffBlock>();
        Split(a, b, 0, a.Length, 0, b.Length, blocks, ct);
        return Merge(blocks);

        int[] Number(IReadOnlyList<T> items)
        {
            var result = new int[items.Count];
            for (int i = 0; i < result.Length; i++)
            {
                if (!numbers.TryGetValue(items[i], out int number)) numbers.Add(items[i], number = numbers.Count);
                result[i] = number;
            }
            return result;
        }
    }

    /// <summary>
    /// Items that occur exactly once on both sides are safe anchors ("patience diff"). They cut big files into small pieces,
    /// keep moved blocks together, and only the pieces between them need the exact search.
    /// </summary>
    private static void Split(int[] a, int[] b, int aFrom, int aTo, int bFrom, int bTo, List<DiffBlock> blocks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (aFrom < aTo && bFrom < bTo && a[aFrom] == b[bFrom]) { aFrom++; bFrom++; }
        while (aFrom < aTo && bFrom < bTo && a[aTo - 1] == b[bTo - 1]) { aTo--; bTo--; }
        if (aFrom == aTo || bFrom == bTo)
        {
            if (aFrom < aTo || bFrom < bTo) blocks.Add(new DiffBlock(aFrom, aTo - aFrom, bFrom, bTo - bFrom));
            return;
        }
        var anchors = Anchors(a, b, aFrom, aTo, bFrom, bTo);
        if (anchors.Count == 0)
        {
            Myers(a, b, aFrom, aTo, bFrom, bTo, blocks, ct);
            return;
        }
        foreach (var (x, y) in anchors)
        {
            // Anchors that the equal start of a piece has already passed are skipped.
            if (x < aFrom || y < bFrom) continue;
            Split(a, b, aFrom, x, bFrom, y, blocks, ct);
            (aFrom, bFrom) = (x + 1, y + 1);
            while (aFrom < aTo && bFrom < bTo && a[aFrom] == b[bFrom]) { aFrom++; bFrom++; }
        }
        Split(a, b, aFrom, aTo, bFrom, bTo, blocks, ct);
    }

    /// <summary>The longest rising row of unique common items.</summary>
    private static List<(int Left, int Right)> Anchors(int[] a, int[] b, int aFrom, int aTo, int bFrom, int bTo)
    {
        var seen = new Dictionary<int, (int Left, int Right)>(); // position, -1 for none yet, -2 for several
        for (int i = aFrom; i < aTo; i++) seen[a[i]] = seen.ContainsKey(a[i]) ? (-2, -1) : (i, -1);
        for (int i = bFrom; i < bTo; i++)
            if (seen.TryGetValue(b[i], out var at)) seen[b[i]] = (at.Left, at.Right == -1 ? i : -2);
        var pairs = new List<(int Left, int Right)>();
        for (int i = aFrom; i < aTo; i++)
            if (seen[a[i]] is { Left: >= 0, Right: >= 0 } pair) pairs.Add(pair);

        var ends = new List<int>(); // index of the pair that ends the best row of each length
        var before = new int[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            int low = 0, high = ends.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (pairs[ends[middle]].Right < pairs[i].Right) low = middle + 1; else high = middle;
            }
            before[i] = low > 0 ? ends[low - 1] : -1;
            if (low == ends.Count) ends.Add(i); else ends[low] = i;
        }
        var row = new List<(int, int)>();
        for (int i = ends.Count > 0 ? ends[^1] : -1; i >= 0; i = before[i]) row.Add(pairs[i]);
        row.Reverse();
        return row;
    }

    /// <summary>The shortest list of changes after Myers.</summary>
    private static void Myers(int[] a, int[] b, int aFrom, int aTo, int bFrom, int bTo, List<DiffBlock> blocks, CancellationToken ct)
    {
        int n = aTo - aFrom, m = bTo - bFrom, limit = Math.Min(n + m, MaxEdits);
        var reach = new int[2 * limit + 3]; // farthest x on each diagonal
        var history = new List<int[]>();
        int offset = limit + 1, edits = -1;
        for (int d = 0; d <= limit && edits < 0; d++)
        {
            if (d % 64 == 0) ct.ThrowIfCancellationRequested();
            history.Add(reach[(offset - d)..(offset + d + 1)]);
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && reach[offset + k - 1] < reach[offset + k + 1]) ? reach[offset + k + 1] : reach[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && a[aFrom + x] == b[bFrom + y]) { x++; y++; }
                reach[offset + k] = x;
                if (x >= n && y >= m) { edits = d; break; }
            }
        }
        if (edits < 0)
        {
            blocks.Add(new DiffBlock(aFrom, n, bFrom, m));
            return;
        }
        // Back from the end, one change per step.
        var steps = new List<DiffBlock>();
        for (int d = edits, x = n, y = m; d > 0; d--)
        {
            int[] row = history[d]; // as it was before step d, for the diagonals -d to d
            int k = x - y;
            bool down = k == -d || (k != d && At(k - 1) < At(k + 1));
            int from = down ? k + 1 : k - 1, px = At(from), py = px - from;
            steps.Add(down ? new DiffBlock(aFrom + px, 0, bFrom + py, 1) : new DiffBlock(aFrom + px, 1, bFrom + py, 0));
            (x, y) = (px, py);

            int At(int diagonal) => row[diagonal + d];
        }
        steps.Reverse();
        blocks.AddRange(steps);
    }

    private static List<DiffBlock> Merge(List<DiffBlock> blocks)
    {
        var merged = new List<DiffBlock>();
        foreach (DiffBlock block in blocks)
        {
            if (merged.Count > 0 && merged[^1] is var last && last.Left + last.LeftCount == block.Left && last.Right + last.RightCount == block.Right)
                merged[^1] = last with { LeftCount = last.LeftCount + block.LeftCount, RightCount = last.RightCount + block.RightCount };
            else merged.Add(block);
        }
        return merged;
    }
}
