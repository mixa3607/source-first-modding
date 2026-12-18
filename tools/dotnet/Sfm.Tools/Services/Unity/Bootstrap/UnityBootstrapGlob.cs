using System.Text;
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
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < trimmed.Length)
        {
            var c = trimmed[i];
            if (c == '*')
            {
                if (i + 1 < trimmed.Length && trimmed[i + 1] == '*')
                {
                    if (i + 2 < trimmed.Length && trimmed[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 3;
                    }
                    else
                    {
                        sb.Append(".*");
                        i += 2;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                    i++;
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else if (c == '[')
            {
                var close = trimmed.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    var inner = trimmed[(i + 1)..close];
                    var negated = inner[0] == '!';
                    if (negated)
                        inner = inner[1..];
                    sb.Append(negated ? "[^" : "[").Append(inner.Replace(@"\", @"\\", StringComparison.Ordinal)).Append(']');
                    i = close + 1;
                }
                else
                {
                    sb.Append(@"\[");
                    i++;
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }

        // Plain directory patterns (e.g. "StreamingAssets/aa") match both the directory and any file under it.
        if (matchDirectorySubtree && !trimmed.EndsWith("**", StringComparison.Ordinal))
            sb.Append("(?:/.*)?");

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }
}
