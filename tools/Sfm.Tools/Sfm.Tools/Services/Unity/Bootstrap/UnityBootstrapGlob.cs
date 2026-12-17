using System.Text;
using System.Text.RegularExpressions;

namespace Sfm.Tools.Services.Unity.Bootstrap;

public static class UnityBootstrapGlob
{
    public static List<Regex> CompileMatchers(IEnumerable<string> patterns) =>
        patterns.Select(GlobToRegex).ToList();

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

    public static Regex GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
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
                var close = glob.IndexOf(']', i + 1);
                if (close > i + 1)
                {
                    sb.Append(glob, i, close - i + 1);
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

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }
}
