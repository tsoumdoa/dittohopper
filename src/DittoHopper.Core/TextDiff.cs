namespace DittoHopper.Core;

/// <summary>One line of a text diff: <see cref="Kind"/> is −1 for a line only in A, +1 for a line only in B, 0 for both.</summary>
public readonly record struct DiffLine(int Kind, string Text)
{
    /// <summary>"- line", "+ line" or "  line".</summary>
    public override string ToString() => (Kind < 0 ? "- " : Kind > 0 ? "+ " : "  ") + Text;
}

/// <summary>A line diff for the document's notes: the longest common subsequence of lines, removals before additions.</summary>
public static class TextDiff
{
    /// <summary>Past this many line pairs the diff gives up on alignment: every A line removed, every B line added.</summary>
    public const int MaxCells = 4_000_000;

    public static IReadOnlyList<DiffLine> Lines(string? from, string? to)
    {
        string[] a = Split(from), b = Split(to);
        // The common start and end need no table.
        int start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        int end = 0;
        while (end < a.Length - start && end < b.Length - start && a[^(end + 1)] == b[^(end + 1)]) end++;
        var result = new List<DiffLine>(a.Length + b.Length);
        result.AddRange(a.Take(start).Select(l => new DiffLine(0, l)));
        int n = a.Length - start - end, m = b.Length - start - end;
        if ((long)n * m > MaxCells)
        {
            result.AddRange(a.Skip(start).Take(n).Select(l => new DiffLine(-1, l)));
            result.AddRange(b.Skip(start).Take(m).Select(l => new DiffLine(1, l)));
        }
        else
        {
            // lcs[i, j]: the common length of a[start + i ..] and b[start + j ..].
            var lcs = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[start + i] == b[start + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[start + x] == b[start + y]) { result.Add(new(0, a[start + x])); x++; y++; }
                else if (y >= m || (x < n && lcs[x + 1, y] >= lcs[x, y + 1])) result.Add(new(-1, a[start + x++]));
                else result.Add(new(1, b[start + y++]));
            }
        }
        result.AddRange(a.Skip(a.Length - end).Select(l => new DiffLine(0, l)));
        return result;
    }

    private static string[] Split(string? s) => string.IsNullOrEmpty(s) ? [] : s.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
}
