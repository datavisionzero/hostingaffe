using System.Text.RegularExpressions;

namespace Hostingaffe.Application.Acts;

public sealed record BrokenPageLink(string Page, string Text, string Target);

public sealed partial class CheckPageLinks(ListPages pages, ReadPage read, ListMachines machines,
    ListInstallations installations, ListSoftware software, ListProviders providers)
{
    // Match the link forms used by ha page check (ADR 0007), including reference definitions.
    [GeneratedRegex("""\[([^\]]*)\]\(([^\s()<>]+)(?:[ \t]+(?:"[^"]*"|'[^']*'))?\)""", RegexOptions.NonBacktracking)]
    private static partial Regex Inline();
    [GeneratedRegex(@"^[ ]{0,3}\[([^\]]+)\]:[ \t]*([^\s]+)", RegexOptions.NonBacktracking)]
    private static partial Regex Definition();
    [GeneratedRegex(@"^[ ]{0,3}(`{3,}|~{3,})", RegexOptions.NonBacktracking)]
    private static partial Regex Fence();
    [GeneratedRegex(@"^(machine|installation|software|provider|page):([a-z0-9]+(?:-[a-z0-9]+)*)(?:#.*)?\z", RegexOptions.NonBacktracking)]
    private static partial Regex Target();

    public async Task<IReadOnlyList<BrokenPageLink>> ExecuteAsync(string? slug, CancellationToken ct)
    {
        var keys = new Dictionary<string, HashSet<string>>();
        IEnumerable<string> slugs;
        if (slug is null)
        {
            var all = await pages.ExecuteAsync(null, null, null, null, ct);
            slugs = all.Select(p => p.Slug);
            keys["page"] = slugs.ToHashSet(StringComparer.Ordinal);
        }
        else slugs = [slug];

        var missing = new List<BrokenPageLink>();
        foreach (var address in slugs)
        {
            var page = await read.ExecuteAsync(address, ct);
            foreach (var link in References(page.Body))
            {
                ct.ThrowIfCancellationRequested();
                var target = Target().Match(link.Groups[2].Value);
                if (!target.Success) continue;
                var kind = target.Groups[1].Value;
                if (!keys.TryGetValue(kind, out var live))
                {
                    IEnumerable<string> names = kind switch
                    {
                        "machine" => (await machines.ExecuteAsync(null, null, true, null, ct)).Select(m => m.Key),
                        "installation" => (await installations.ExecuteAsync(null, null, null, null, null, null, null, null, true, ct)).Select(i => i.Key),
                        "software" => (await software.ExecuteAsync(ct)).Select(s => s.Key),
                        "provider" => (await providers.ExecuteAsync(ct)).Select(p => p.Key),
                        _ => (await pages.ExecuteAsync(null, null, null, null, ct)).Select(p => p.Slug)
                    };
                    keys[kind] = live = names.ToHashSet(StringComparer.Ordinal);
                }
                if (!live.Contains(target.Groups[2].Value))
                    missing.Add(new(page.Slug, link.Groups[1].Value, link.Groups[2].Value));
            }
        }
        return missing;
    }

    private static IEnumerable<Match> References(string markdown)
    {
        string fence = "";
        using var lines = new StringReader(markdown);
        while (lines.ReadLine() is { } line)
        {
            var delimiter = Fence().Match(line);
            if (delimiter.Success)
            {
                var run = delimiter.Groups[1].Value;
                if (fence.Length == 0) fence = run;
                else if (fence[0] == run[0] && run.Length >= fence.Length) fence = "";
                continue;
            }
            if (fence.Length != 0) continue;
            foreach (Match match in Inline().Matches(line)) yield return match;
            var definition = Definition().Match(line);
            if (definition.Success) yield return definition;
        }
    }
}
