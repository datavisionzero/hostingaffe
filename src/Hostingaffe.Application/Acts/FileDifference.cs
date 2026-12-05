using System.Text;
using Hostingaffe.Domain;

namespace Hostingaffe.Application.Acts;

public sealed class FileDifference(ReadFile read)
{
    public async Task<string> ExecuteAsync(AnchorKind owner, string key, string path, int? from, int? to, CancellationToken ct)
    {
        var current = await read.ExecuteAsync(owner, key, path, to, ct);
        var previous = from ?? current.Revision - 1;
        if (previous < 1 && current.Revision == 1)
            throw Refusal.Validation("from", $"{path} has one revision; there is nothing to compare it with.");

        var old = previous < 1 ? "" : (await read.ExecuteAsync(owner, key, path, previous, ct)).Content;
        return Unified(path, Math.Max(0, previous), current.Revision, old, current.Content, ct);
    }

    // Match ha's three context lines, deletion-first tie break and bounded LCS table.
    internal static string Unified(string path, int from, int to, string older, string newer, CancellationToken ct)
    {
        static string[] Lines(string s) => s == "" ? [] : (s.EndsWith('\n') ? s[..^1] : s).Split('\n');
        var a = Lines(older);
        var b = Lines(newer);
        int prefix = 0, suffix = 0;
        while (prefix < Math.Min(a.Length, b.Length) && a[prefix] == b[prefix]) prefix++;
        while (suffix < Math.Min(a.Length, b.Length) - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
        int n = a.Length - prefix - suffix, m = b.Length - prefix - suffix;
        var edits = new List<(char Mark, string Text)>();
        for (int i = 0; i < prefix; i++) edits.Add((' ', a[i]));

        int x = 0, y = 0;
        if (n > 0 && m > 0 && (long)n * m <= 4_000_000)
        {
            var common = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                for (int j = m - 1; j >= 0; j--)
                    common[i, j] = a[prefix + i] == b[prefix + j] ? 1 + common[i + 1, j + 1]
                        : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
            while (x < n && y < m)
            {
                if (a[prefix + x] == b[prefix + y])
                {
                    edits.Add((' ', a[prefix + x++]));
                    y++;
                }
                else if (common[x + 1, y] >= common[x, y + 1]) edits.Add(('-', a[prefix + x++]));
                else edits.Add(('+', b[prefix + y++]));
            }
        }
        while (x < n) edits.Add(('-', a[prefix + x++]));
        while (y < m) edits.Add(('+', b[prefix + y++]));
        for (int i = a.Length - suffix; i < a.Length; i++) edits.Add((' ', a[i]));

        var result = new StringBuilder($"--- {path}@{from}\n+++ {path}@{to}\n");
        int oldLine = 1, newLine = 1, start = 0, lastChange = -1, oldStart = 0, newStart = 0;
        void Close(int end)
        {
            result.Append($"@@ -{oldStart},{oldLine - oldStart} +{newStart},{newLine - newStart} @@\n");
            for (int k = start; k < end; k++) result.Append(edits[k].Mark).Append(edits[k].Text).Append('\n');
            lastChange = -1;
        }
        for (int i = 0; i < edits.Count; i++)
        {
            var mark = edits[i].Mark;
            if (mark != ' ')
            {
                if (lastChange < 0)
                {
                    start = Math.Max(0, i - 3);
                    oldStart = oldLine - (i - start);
                    newStart = newLine - (i - start);
                }
                lastChange = i;
            }
            else if (lastChange >= 0 && i - lastChange > 3) Close(i);
            if (mark != '+') oldLine++;
            if (mark != '-') newLine++;
        }
        if (lastChange >= 0) Close(edits.Count);
        return result.ToString();
    }
}
