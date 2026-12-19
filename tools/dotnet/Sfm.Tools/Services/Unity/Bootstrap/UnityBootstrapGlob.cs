using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Unity.Bootstrap;

public static class UnityBootstrapGlob
{
    public static List<Regex> CompileMatchers(IEnumerable<string> patterns) =>
        patterns.Select(p => GlobToRegex(p, matchDirectorySubtree: true)).ToList();

    public static bool IsExcluded(string relPosix, IReadOnlyList<Regex> matchers)
    {
        if (matchers.Count == 0) return false;
        var slash = relPosix.LastIndexOf('/');
        var baseName = slash >= 0 ? relPosix[(slash + 1)..] : relPosix;
        foreach (var rx in matchers)
        {
            if (rx.IsMatch(relPosix) || rx.IsMatch(baseName))
                return true;
        }

        return false;
    }

    public static Regex GlobToRegex(string glob, bool matchDirectorySubtree = false)
    {
        var trimmed = glob.TrimEnd('/');
        var pattern = Regex.Escape(trimmed)
            .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace(@"\?", "[^/]", StringComparison.Ordinal);

        // Plain directory patterns (e.g. "StreamingAssets/aa") match both the directory and any file under it.
        if (matchDirectorySubtree && !trimmed.EndsWith("**", StringComparison.Ordinal))
            pattern += "(?:/.*)?";

        return new Regex($"^{pattern}$", RegexOptions.CultureInvariant);
    }
}
